using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry;
using TayOs.Plugins;
using TayOs.Provider.Idaho511;
using TayOs.Provider.Udot;
using TayOs.Services;
using Xunit;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class Ibi511Tests
{
    private const string Idaho = "idaho-511";
    private const string Utah = "udot-traffic";
    private const string IdahoFeed = """
        [
          {"Id": 900, "Source": "INET", "SourceId": "450", "Roadway": "I-84", "Latitude": 43.6, "Longitude": -116.2,
           "Location": "Boise interchange", "Views": [
             {"Id": 20, "Status": "Enabled", "Description": "Looking west", "Url": "https://www.udottraffic.utah.gov/map/Cctv/999"},
             {"Id": 21, "Status": "Disabled", "Description": "Offline"},
             {"Id": 22, "Status": "Enabled"},
             {"Id": 23, "Status": "Inactive"}
           ]},
          {"Id": 901, "Roadway": "i-84", "Latitude": 92, "Location": "East Boise", "Views": [
             {"Id": 24, "Status": "Enabled"}
           ]}
        ]
        """;
    private const string UtahFeed = """
        [
          {"Id": 15157, "Source": "ADX", "SourceId": "79854", "Roadway": "River Rd", "Latitude": 37.09, "Longitude": -113.55,
           "Location": "River Rd at 700 S ", "Views": [{"Id": 20, "Status": "Enabled", "Description": ""}]}
        ]
        """;
    private const string IdahoKey = "fixture+idaho/&";
    private const string UtahKey = "fixture-utah";

    [Fact]
    public async Task ExpandsEnabledViewsAndGroupsByRoadwayWithoutConfusingCameraAndViewIds()
    {
        var upstream = new Upstream();
        await using var services = Build(upstream, idahoKey: IdahoKey, utahKey: UtahKey);
        var owner = new TestUser([Idaho, Utah]);
        var idaho = Catalog(services, Idaho);
        var utah = Catalog(services, Utah);

        Assert.Equal(new TrafficCameraGroup("i-84", "I-84", 3), Assert.Single(await idaho.ListGroupsAsync(owner, default)));
        Assert.Equal(["20", "22", "24"], (await idaho.ListGroupAsync(owner, "i-84", default)).Select(x => x.CameraId));
        Assert.Equal("Boise interchange - Looking west", (await idaho.FindAsync(owner, "20", default))?.Name);
        Assert.Equal("Boise interchange", (await idaho.FindAsync(owner, "22", default))?.Name);
        Assert.Equal(new TrafficCameraLocation(43.6, -116.2), (await idaho.ListLocatedAsync(owner, default))[0].Location);
        Assert.Equal(["20", "22"], (await idaho.ListLocatedAsync(owner, default)).Select(x => x.CameraId));
        foreach (var id in new[] { "21", "23", "900" })
            Assert.False(idaho.IsListedInCache(id));
        Assert.Equal("River Rd at 700 S", (await utah.FindAsync(owner, "20", default))?.Name);
        Assert.Equal(new TrafficCameraGroup("river rd", "River Rd", 1), Assert.Single(await utah.ListGroupsAsync(owner, default)));
        Assert.Equal(["?key=fixture%2Bidaho%2F%26&format=json", "?key=fixture-utah&format=json"],
            upstream.Requests.Select(uri => uri.Query));
        Assert.All(upstream.Requests, uri => Assert.Equal("/api/v2/get/cameras", uri.AbsolutePath));
    }

    [Fact]
    public async Task SourceWithoutAKeyMakesNoRequestsAndEachConfiguredSourceRequiresItsOwnOptIn()
    {
        var upstream = new Upstream();
        await using (var services = Build(upstream, idahoKey: " ", utahKey: UtahKey))
        {
            Assert.Equal([new(Idaho, false), new(Utah, true)], services.GetServices<IntegrationProviderHostSetting>().ToArray());
            await Assert.ThrowsAsync<ProviderDisabledException>(() => Catalog(services, Idaho)
                .ListGroupsAsync(new TestUser([Idaho]), default));
            Assert.Empty(upstream.Requests);
        }

        await using var configured = Build(upstream, idahoKey: IdahoKey, utahKey: UtahKey);
        var idaho = Catalog(configured, Idaho);
        var utah = Catalog(configured, Utah);
        Assert.True(idaho.Provider.RequiresSetup);
        Assert.True(utah.Provider.RequiresSetup);
        await idaho.ListGroupsAsync(new TestUser([Idaho]), default);
        await utah.ListGroupsAsync(new TestUser([Utah]), default);
        await Assert.ThrowsAsync<ProviderDisabledException>(() => idaho.ListGroupsAsync(new TestUser([Utah]), default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => utah.ListGroupsAsync(new TestUser([Idaho]), default));
        Assert.Equal(["511.idaho.gov", "www.udottraffic.utah.gov"], upstream.Requests.Select(uri => uri.Host));
    }

    [Fact]
    public async Task CoalescesOwnersAndKeepsLastGoodForADayAfterAFailureWithoutLeakingTheKey()
    {
        var clock = new FakeTimeProvider();
        var log = new CaptureLog();
        var upstream = new Upstream();
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        upstream.Send = (_, _) => response.Task;
        await using var services = Build(upstream, clock, log, IdahoKey);
        var idaho = Catalog(services, Idaho);
        using var canceled = new CancellationTokenSource();
        var abandoning = idaho.ListGroupsAsync(new TestUser([Idaho]), canceled.Token);
        var owners = Enumerable.Range(0, 12).Select(_ => idaho.ListGroupsAsync(new TestUser([Idaho]), default)).ToArray();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoning);
        Assert.Single(upstream.Requests);
        response.SetResult(Json(IdahoFeed));
        var initial = await Task.WhenAll(owners);
        Assert.All(initial, groups => Assert.Equal(3, Assert.Single(groups).Count));

        upstream.Send = (request, _) =>
        {
            Assert.True(Sdk.SuppressInstrumentation);
            throw new HttpRequestException(request.AbsoluteUri, null, HttpStatusCode.TooManyRequests);
        };
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        await idaho.ListGroupsAsync(new TestUser([Idaho]), default);
        Assert.Single(upstream.Requests);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(initial[0], await idaho.ListGroupsAsync(new TestUser([Idaho]), default));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(initial[0], await idaho.ListGroupsAsync(new TestUser([Idaho]), default));
        Assert.Equal(2, upstream.Requests.Count);
        var warning = Assert.Single(log.Messages);
        Assert.Contains("TooManyRequests", warning);
        Assert.DoesNotContain("fixture", warning);
        Assert.DoesNotContain("key=", warning);
        Assert.Null(idaho.IsListedInCache("20"));
    }

    [Fact]
    public async Task RejectsOversizedCatalogAndDoesNotRetryAfterFailure()
    {
        var upstream = new Upstream
        {
            Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[8 * 1024 * 1024 + 1]),
            }),
        };
        await using var services = Build(upstream, idahoKey: IdahoKey);
        var idaho = Catalog(services, Idaho);
        var user = new TestUser([Idaho]);
        var error = await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => idaho.ListGroupsAsync(user, default));
        Assert.Null(error.InnerException);
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => idaho.ListGroupsAsync(user, default));
        Assert.Single(upstream.Requests);
    }

    [Fact]
    public async Task AStalledCatalogReadStopsAtTheDeadlineAndDoesNotRetry()
    {
        var clock = new FakeTimeProvider();
        var upstream = new Upstream
        {
            Send = async (_, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("The fixture was not canceled.");
            },
        };
        await using var services = Build(upstream, clock, idahoKey: IdahoKey);
        var catalog = Catalog(services, Idaho);
        var owner = new TestUser([Idaho]);
        var pending = catalog.ListGroupsAsync(owner, default);

        Assert.Single(upstream.Requests);
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.False(pending.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => pending);
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.ListGroupsAsync(owner, default));
        Assert.Single(upstream.Requests);
    }

    [Theory]
    [InlineData(Idaho, "511.idaho.gov", "Idaho Transportation Department")]
    [InlineData(Utah, "www.udottraffic.utah.gov", "UDOT")]
    public async Task SnapshotsUseOnlyTheCatalogSourcesOwnHostAndRespectMaxAge(string source, string host, string agency)
    {
        var clock = new FakeTimeProvider();
        var upstream = new Upstream();
        await using var services = Build(upstream, clock, idahoKey: IdahoKey, utahKey: UtahKey);
        var reader = services.GetServices<ITrafficSnapshotReader>().Single(item => item.Provider.Id == source);
        var owner = new TestUser([source], new SavedTrafficCamera(1, source, "20", "Saved"));
        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(owner, "22", default));
        Assert.Empty(upstream.Requests);

        var first = await reader.ReadAsync(owner, "20", default);
        Assert.Equal(TrafficSnapshotState.Available, first.State);
        Assert.StartsWith($"/traffic/cameras/{source}/images/", first.ImageUrl);
        Assert.Equal(new TrafficImageCredit($"Camera image provided by {agency}", new($"https://{host}/")), reader.Credit);
        var cache = services.GetServices<ICachedImageReader>().Single(item => item.RoutePrefix == $"/traffic/cameras/{source}/images");
        Assert.NotNull(cache.Read(Guid.Parse(first.ImageUrl!.Split('/')[^1])));
        clock.Advance(TimeSpan.FromSeconds(19));
        Assert.Equal(first, await reader.ReadAsync(owner, "20", default));
        Assert.Equal(2, upstream.Requests.Count);

        // A redirect to another source returns unavailable; only the fixed same-source endpoint was requested.
        upstream.Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://another.example/map/Cctv/20") },
        });
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(owner, "20", default));
        Assert.Equal(2, upstream.Requests.Skip(1).Count(uri => uri.AbsoluteUri == $"https://{host}/map/Cctv/20"));
        Assert.All(upstream.Requests, request => Assert.Equal(host, request.Host));
    }

    [Theory]
    [InlineData(Idaho)]
    [InlineData(Utah)]
    public async Task TheAgencyNoFeedPlaceholderIsUnavailableWithoutAnImmediateRetryButAnotherPngIsServed(string source)
    {
        // Both hosts return this PNG with HTTP 200 for a view with no live image.
        var placeholder = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ibi511-placeholder.png"));
        var clock = new FakeTimeProvider();
        var upstream = new Upstream();
        await using var services = Build(upstream, clock, idahoKey: IdahoKey, utahKey: UtahKey);
        var reader = services.GetServices<ITrafficSnapshotReader>().Single(item => item.Provider.Id == source);
        var owner = new TestUser([source], new SavedTrafficCamera(1, source, "20", "Saved"));
        var image = placeholder;
        var send = upstream.Send;
        upstream.Send = (uri, ct) => uri.AbsolutePath.StartsWith("/map/Cctv/", StringComparison.Ordinal)
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new ByteArrayContent(image) { Headers = { ContentType = new("image/png") } },
            })
            : send(uri, ct);

        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(owner, "20", default));
        Assert.Equal(TrafficSnapshot.Unavailable, await reader.ReadAsync(owner, "20", default));
        Assert.Single(upstream.Requests, uri => uri.AbsolutePath == "/map/Cctv/20");

        image = [.. placeholder[..^1], (byte)(placeholder[^1] ^ 0xFF)];
        clock.Advance(TimeSpan.FromMinutes(2));
        var served = await reader.ReadAsync(owner, "20", default);
        Assert.Equal(TrafficSnapshotState.Available, served.State);
        Assert.Equal(2, upstream.Requests.Count(uri => uri.AbsolutePath == "/map/Cctv/20"));
    }

    private static ITrafficCameraCatalog Catalog(IServiceProvider services, string source) =>
        services.GetServices<ITrafficCameraCatalog>().Single(catalog => catalog.Provider.Id == source);

    private static ServiceProvider Build(Upstream upstream, TimeProvider? clock = null, CaptureLog? log = null,
        string? idahoKey = null, string? utahKey = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[ProviderHostKey.ConfigurationKey(Idaho)] = idahoKey;
        builder.Configuration[ProviderHostKey.ConfigurationKey(Utah)] = utahKey;
        builder.Services.AddLogging(logging =>
        {
            if (log is not null)
                logging.AddProvider(log);
        });
        builder.Services.AddSingleton(clock ?? new FakeTimeProvider());
        builder.Services.AddSingleton<IHttpClientFactory>(upstream);
        builder.TayOs.AddIdaho511().AddUdot().AddIdaho511().AddUdot();
        return builder.Services.BuildServiceProvider();
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Upstream : IHttpClientFactory
    {
        public ConcurrentQueue<Uri> Requests { get; } = new();
        public Func<Uri, CancellationToken, Task<HttpResponseMessage>> Send { get; set; } = (uri, _) => Task.FromResult(
            uri.AbsolutePath.StartsWith("/map/Cctv/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46])
                    {
                        Headers = { ContentType = new("image/jpeg") },
                    },
                    Headers = { CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromSeconds(20) } },
                }
                : Json(uri.Host == "511.idaho.gov" ? IdahoFeed : UtahFeed));

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(Upstream upstream) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var uri = request.RequestUri!;
                upstream.Requests.Enqueue(uri);
                return upstream.Send(uri, ct);
            }
        }
    }

    private sealed class TestUser(string[] enabled, params SavedTrafficCamera[] saved) : ITayOsUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection
        {
            [typeof(IUserProviders)] = new Choices(enabled),
            [typeof(ITrafficCameras)] = new Cameras(saved),
        };
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class Choices(string[] enabled) : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(enabled.Contains(providerId));
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool value, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Cameras(SavedTrafficCamera[] saved) : ITrafficCameras
    {
        public Task<IReadOnlyList<SavedTrafficCamera>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SavedTrafficCamera>>(saved);
        public Task<AddTrafficCameraResult> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ResumeAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class CaptureLog : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Messages.Add(formatter(state, exception) + exception?.ToString());
        }
        public void Dispose() { }
    }
}
