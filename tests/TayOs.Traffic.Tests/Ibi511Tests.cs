using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry;
using TayOs.Plugins;
using TayOs.Provider.Ibi511;
using TayOs.Services;
using Xunit;
using TayOs.Testing.Fakes;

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

    [Theory]
    [InlineData(Idaho, "511.idaho.gov", "i-84", "I-84", 3, "?key=fixture%2Bidaho%2F%26&format=json")]
    [InlineData(Utah, "www.udottraffic.utah.gov", "river rd", "River Rd", 1, "?key=fixture-utah&format=json")]
    public async Task ExpandsEnabledViewsAndGroupsByRoadwayWithoutConfusingCameraAndViewIds(
        string source, string hostname, string groupId, string roadway, int count, string query)
    {
        // Arrange
        var upstream = new Upstream();
        await using var host = Build(upstream, idahoKey: IdahoKey, utahKey: UtahKey);
        var catalog = Catalog(host.Services, source);
        var owner = new TestUser([source]);

        // Act
        var groups = await catalog.ListGroupsAsync(owner, default);

        // Assert
        Assert.Equal(new TrafficCameraGroup(groupId, roadway, count), Assert.Single(groups));
        Assert.True(catalog.Provider.RequiresSetup);
        var request = Assert.Single(upstream.Requests);
        Assert.Equal(hostname, request.Host);
        Assert.Equal("/api/v2/get/cameras", request.AbsolutePath);
        Assert.Equal(query, request.Query);
    }

    [Fact]
    public async Task ListsEnabledViewIdsForTheRoadway()
    {
        // Arrange
        await using var host = Build(new Upstream(), idahoKey: IdahoKey);
        var catalog = Catalog(host.Services, Idaho);
        var owner = new TestUser([Idaho]);

        // Act
        var cameras = await catalog.ListGroupAsync(owner, "i-84", default);

        // Assert
        Assert.Equal(["20", "22", "24"], cameras.Select(camera => camera.CameraId));
    }

    [Theory]
    [InlineData(Idaho, "20", "Boise interchange - Looking west")]
    [InlineData(Idaho, "22", "Boise interchange")]
    [InlineData(Utah, "20", "River Rd at 700 S")]
    public async Task FindsTheViewNameWithinItsOwnSource(string source, string viewId, string name)
    {
        // Arrange
        await using var host = Build(new Upstream(), idahoKey: IdahoKey, utahKey: UtahKey);
        var catalog = Catalog(host.Services, source);
        var owner = new TestUser([Idaho, Utah]);
        var otherSource = source == Idaho ? Utah : Idaho;
        await Catalog(host.Services, otherSource).FindAsync(owner, "20", default);

        // Act
        var camera = await catalog.FindAsync(owner, viewId, default);

        // Assert
        Assert.Equal(name, camera?.Name);
    }

    [Fact]
    public async Task ListsOnlyEnabledViewsWithValidLocations()
    {
        // Arrange
        await using var host = Build(new Upstream(), idahoKey: IdahoKey);
        var catalog = Catalog(host.Services, Idaho);
        var owner = new TestUser([Idaho]);

        // Act
        var cameras = await catalog.ListLocatedAsync(owner, default);

        // Assert
        Assert.Equal(new TrafficCameraLocation(43.6, -116.2), cameras[0].Location);
        Assert.Equal(["20", "22"], cameras.Select(camera => camera.CameraId));
    }

    [Theory]
    [InlineData("21")]
    [InlineData("23")]
    [InlineData("900")]
    public async Task DoesNotCacheDisabledViewsInactiveViewsOrCameraIds(string id)
    {
        // Arrange
        await using var host = Build(new Upstream(), idahoKey: IdahoKey);
        var catalog = Catalog(host.Services, Idaho);
        await catalog.ListGroupsAsync(new TestUser([Idaho]), default);

        // Act
        var listed = catalog.IsListedInCache(id);

        // Assert
        Assert.False(listed);
    }

    [Fact]
    public async Task HostSettingsReportEachSourcesKeyConfiguration()
    {
        // Arrange
        await using var host = Build(new Upstream(), idahoKey: " ", utahKey: UtahKey);

        // Act
        var settings = host.Services.GetServices<IntegrationProviderHostSetting>().ToArray();

        // Assert
        Assert.Equal([new(Idaho, false), new(Utah, true)], settings);
    }

    [Fact]
    public async Task SourceWithoutAKeyMakesNoRequests()
    {
        // Arrange
        var upstream = new Upstream();
        await using var host = Build(upstream, idahoKey: " ", utahKey: UtahKey);
        var catalog = Catalog(host.Services, Idaho);
        var owner = new TestUser([Idaho]);

        // Act
        var denied = await Record.ExceptionAsync(() => catalog.ListGroupsAsync(owner, default));

        // Assert
        Assert.IsType<ProviderDisabledException>(denied);
        Assert.Empty(upstream.Requests);
    }

    [Theory]
    [InlineData(Idaho, Utah)]
    [InlineData(Utah, Idaho)]
    public async Task EachConfiguredSourceRequiresItsOwnOptIn(string source, string otherSource)
    {
        // Arrange
        var upstream = new Upstream();
        await using var host = Build(upstream, idahoKey: IdahoKey, utahKey: UtahKey);
        var catalog = Catalog(host.Services, source);
        var owner = new TestUser([otherSource]);
        await catalog.ListGroupsAsync(new TestUser([source]), default);

        // Act
        var denied = await Record.ExceptionAsync(() => catalog.ListGroupsAsync(owner, default));

        // Assert
        Assert.IsType<ProviderDisabledException>(denied);
        Assert.Single(upstream.Requests);
    }

    [Fact]
    public async Task ConcurrentOwnersShareTheRefreshEvenWhenOneAbandonsIt()
    {
        // Arrange
        var upstream = new Upstream();
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        upstream.Send = (_, _) => response.Task;
        await using var host = Build(upstream, idahoKey: IdahoKey);
        var catalog = Catalog(host.Services, Idaho);
        using var canceled = new CancellationTokenSource();
        var abandoning = catalog.ListGroupsAsync(new TestUser([Idaho]), canceled.Token);
        var waiting = Enumerable.Range(0, 12)
            .Select(_ => catalog.ListGroupsAsync(new TestUser([Idaho]), default)).ToArray();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoning.WaitAsync(TimeSpan.FromSeconds(5)));

        // Act
        response.SetResult(Json(IdahoFeed));

        // Assert
        Assert.All(await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(5)),
            groups => Assert.Equal(3, Assert.Single(groups).Count));
        Assert.Single(upstream.Requests);
    }

    [Theory]
    [InlineData(86399, 1, true)]
    [InlineData(86400, 2, false)]
    [InlineData(86460, 2, false)]
    public async Task ServesLastGoodGroupsBeforeExpiryAndAfterAFailedRefresh(
        int elapsedSeconds, int expectedRequests, bool isCurrent)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var log = new CaptureLog();
        var upstream = new Upstream();
        await using var host = Build(upstream, clock, log, IdahoKey);
        var catalog = Catalog(host.Services, Idaho);
        var initial = await catalog.ListGroupsAsync(new TestUser([Idaho]), default);
        var instrumentationSuppressed = false;
        upstream.Send = (request, _) =>
        {
            instrumentationSuppressed = Sdk.SuppressInstrumentation;
            throw new HttpRequestException(request.AbsoluteUri, null, HttpStatusCode.TooManyRequests);
        };
        if (elapsedSeconds > 86400)
        {
            clock.Advance(TimeSpan.FromDays(1));
            await catalog.ListGroupsAsync(new TestUser([Idaho]), default);
            clock.Advance(TimeSpan.FromSeconds(elapsedSeconds - 86400));
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));
        }

        // Act
        var groups = await catalog.ListGroupsAsync(new TestUser([Idaho]), default);

        // Assert
        Assert.Equal(initial, groups);
        Assert.Equal(expectedRequests, upstream.Requests.Count);
        Assert.Equal(isCurrent ? true : (bool?)null, catalog.IsListedInCache("20"));
        if (!isCurrent)
        {
            Assert.True(instrumentationSuppressed);
            var warning = Assert.Single(log.Messages);
            Assert.Contains("TooManyRequests", warning);
            Assert.DoesNotContain("fixture", warning);
            Assert.DoesNotContain("key=", warning);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsOversizedCatalogAndDoesNotRetryAfterFailure(bool alreadyFailed)
    {
        // Arrange
        var upstream = new Upstream
        {
            Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[8 * 1024 * 1024 + 1]),
            }),
        };
        await using var host = Build(upstream, idahoKey: IdahoKey);
        var catalog = Catalog(host.Services, Idaho);
        var owner = new TestUser([Idaho]);
        if (alreadyFailed)
            await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => catalog.ListGroupsAsync(owner, default));

        // Act
        var failure = await Record.ExceptionAsync(() => catalog.ListGroupsAsync(owner, default));

        // Assert
        var error = Assert.IsType<TrafficCatalogUnavailableException>(failure);
        Assert.Null(error.InnerException);
        Assert.Single(upstream.Requests);
    }

    [Fact]
    public async Task AStalledCatalogReadStopsAtTheDeadline()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = StalledUpstream();
        await using var host = Build(upstream, clock, idahoKey: IdahoKey);
        var catalog = Catalog(host.Services, Idaho);
        var pending = catalog.ListGroupsAsync(new TestUser([Idaho]), default);
        clock.Advance(TimeSpan.FromSeconds(29));
        var completedBeforeDeadline = pending.IsCompleted;

        // Act
        clock.Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.False(completedBeforeDeadline);
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(upstream.Requests);
    }

    [Fact]
    public async Task AStalledCatalogReadDoesNotRetryImmediatelyAfterTheDeadline()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = StalledUpstream();
        await using var host = Build(upstream, clock, idahoKey: IdahoKey);
        var catalog = Catalog(host.Services, Idaho);
        var owner = new TestUser([Idaho]);
        var pending = catalog.ListGroupsAsync(owner, default);
        clock.Advance(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));

        // Act
        var failure = await Record.ExceptionAsync(() => catalog.ListGroupsAsync(owner, default).WaitAsync(TimeSpan.FromSeconds(5)));

        // Assert
        Assert.IsType<TrafficCatalogUnavailableException>(failure);
        Assert.Single(upstream.Requests);
    }

    [Theory]
    [InlineData(Idaho)]
    [InlineData(Utah)]
    public async Task AnUnsavedViewDoesNotRequestASnapshot(string source)
    {
        // Arrange
        var upstream = new Upstream();
        await using var host = Build(upstream, idahoKey: IdahoKey, utahKey: UtahKey);
        var reader = SnapshotReader(host.Services, source);
        var owner = OwnerWithSavedView(source);

        // Act
        var snapshot = await reader.ReadAsync(owner, "22", default);

        // Assert
        Assert.Equal(TrafficSnapshot.Unavailable, snapshot);
        Assert.Empty(upstream.Requests);
    }

    [Theory]
    [InlineData(Idaho, "511.idaho.gov", "Idaho Transportation Department")]
    [InlineData(Utah, "www.udottraffic.utah.gov", "UDOT")]
    public async Task SnapshotsUseOnlyTheCatalogSourcesOwnHost(string source, string hostname, string agency)
    {
        // Arrange
        var upstream = new Upstream();
        await using var host = Build(upstream, idahoKey: IdahoKey, utahKey: UtahKey);
        var reader = SnapshotReader(host.Services, source);
        var owner = OwnerWithSavedView(source);
        var cache = host.Services.GetServices<ICachedImageReader>().Single(item => item.RoutePrefix == $"/traffic/cameras/{source}/images");

        // Act
        var snapshot = await reader.ReadAsync(owner, "20", default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.StartsWith($"/traffic/cameras/{source}/images/", snapshot.ImageUrl);
        Assert.NotNull(cache.Read(Guid.Parse(snapshot.ImageUrl!.Split('/')[^1])));
        Assert.Equal(new TrafficImageCredit($"Camera image provided by {agency}", new($"https://{hostname}/")), reader.Credit);
        Assert.Equal(2, upstream.Requests.Count);
        Assert.Equal($"https://{hostname}/map/Cctv/20", upstream.Requests.Last().AbsoluteUri);
        Assert.All(upstream.Requests, request => Assert.Equal(hostname, request.Host));
    }

    [Theory]
    [InlineData(Idaho, "511.idaho.gov")]
    [InlineData(Utah, "www.udottraffic.utah.gov")]
    public async Task ARepeatedSnapshotReadWithinMaxAgeUsesTheCachedImage(string source, string hostname)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new Upstream();
        await using var host = Build(upstream, clock, idahoKey: IdahoKey, utahKey: UtahKey);
        var reader = SnapshotReader(host.Services, source);
        var owner = OwnerWithSavedView(source);
        var initial = await reader.ReadAsync(owner, "20", default);
        clock.Advance(TimeSpan.FromSeconds(19));

        // Act
        var snapshot = await reader.ReadAsync(owner, "20", default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Available, snapshot.State);
        Assert.Equal(initial, snapshot);
        Assert.Single(upstream.Requests, uri => uri.AbsoluteUri == $"https://{hostname}/map/Cctv/20");
    }

    [Theory]
    [InlineData(Idaho, "511.idaho.gov")]
    [InlineData(Utah, "www.udottraffic.utah.gov")]
    public async Task ARefreshAtMaxAgeDoesNotFollowARedirectToAnotherSource(string source, string hostname)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var upstream = new Upstream();
        await using var host = Build(upstream, clock, idahoKey: IdahoKey, utahKey: UtahKey);
        var reader = SnapshotReader(host.Services, source);
        var owner = OwnerWithSavedView(source);
        await reader.ReadAsync(owner, "20", default);
        upstream.Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://another.example/map/Cctv/20") },
        });
        clock.Advance(TimeSpan.FromSeconds(20));

        // Act
        var snapshot = await reader.ReadAsync(owner, "20", default);

        // Assert
        Assert.Equal(TrafficSnapshot.Unavailable, snapshot);
        Assert.Equal(2, upstream.Requests.Skip(1).Count(uri => uri.AbsoluteUri == $"https://{hostname}/map/Cctv/20"));
        Assert.All(upstream.Requests, request => Assert.Equal(hostname, request.Host));
    }

    [Theory]
    [InlineData(Idaho)]
    [InlineData(Utah)]
    public async Task APngOtherThanTheAgencyNoFeedPlaceholderIsServedAfterTheRetryInterval(string source)
    {
        // Arrange
        var placeholder = await ReadPlaceholderAsync();
        var clock = new FakeTimeProvider();
        var upstream = new Upstream();
        var send = upstream.Send;
        upstream.Send = WithPng(send, placeholder);
        await using var host = Build(upstream, clock, idahoKey: IdahoKey, utahKey: UtahKey);
        var reader = SnapshotReader(host.Services, source);
        var owner = OwnerWithSavedView(source);
        await reader.ReadAsync(owner, "20", default);
        upstream.Send = WithPng(send, [.. placeholder[..^1], (byte)(placeholder[^1] ^ 0xFF)]);
        clock.Advance(TimeSpan.FromMinutes(2));

        // Act
        var served = await reader.ReadAsync(owner, "20", default);

        // Assert
        Assert.Equal(TrafficSnapshotState.Available, served.State);
        Assert.Equal(2, upstream.Requests.Count(uri => uri.AbsolutePath == "/map/Cctv/20"));
    }

    [Theory]
    [InlineData(Idaho, false)]
    [InlineData(Idaho, true)]
    [InlineData(Utah, false)]
    [InlineData(Utah, true)]
    public async Task TheAgencyNoFeedPlaceholderIsUnavailableWithoutAnImmediateRetry(string source, bool alreadyRead)
    {
        // Arrange
        var placeholder = await ReadPlaceholderAsync();
        var upstream = new Upstream();
        upstream.Send = WithPng(upstream.Send, placeholder);
        await using var host = Build(upstream, idahoKey: IdahoKey, utahKey: UtahKey);
        var reader = SnapshotReader(host.Services, source);
        var owner = OwnerWithSavedView(source);
        if (alreadyRead)
            await reader.ReadAsync(owner, "20", default);

        // Act
        var snapshot = await reader.ReadAsync(owner, "20", default);

        // Assert
        Assert.Equal(TrafficSnapshot.Unavailable, snapshot);
        Assert.Single(upstream.Requests, uri => uri.AbsolutePath == "/map/Cctv/20");
    }

    private static ITrafficCameraCatalog Catalog(IServiceProvider services, string source) =>
        services.GetServices<ITrafficCameraCatalog>().Single(catalog => catalog.Provider.Id == source);

    private static ITrafficSnapshotReader SnapshotReader(IServiceProvider services, string source) =>
        services.GetServices<ITrafficSnapshotReader>().Single(reader => reader.Provider.Id == source);

    private static TestUser OwnerWithSavedView(string source) => new([source], new SavedTrafficCamera(1, source, "20", "Saved"));

    private static Task<byte[]> ReadPlaceholderAsync() =>
        File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ibi511-placeholder.png"));

    private static Func<Uri, CancellationToken, Task<HttpResponseMessage>> WithPng(
        Func<Uri, CancellationToken, Task<HttpResponseMessage>> fallback, byte[] image) =>
        (uri, ct) => uri.AbsolutePath.StartsWith("/map/Cctv/", StringComparison.Ordinal)
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(image) { Headers = { ContentType = new("image/png") } },
            })
            : fallback(uri, ct);

    private static Upstream StalledUpstream() => new()
    {
        Send = async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The fixture was not canceled.");
        },
    };

    private static TayOsTestHost Build(Upstream upstream, TimeProvider? clock = null, CaptureLog? log = null,
        string? idahoKey = null, string? utahKey = null)
    {
        var host = new TayOsTestHost()
            .With<IHttpClientFactory>(upstream)
            .With(clock ?? new FakeTimeProvider());
        if (log is not null)
            host.With<ILoggerProvider>(log);

        return host.Configure(builder =>
        {
            builder.Builder.Configuration[ProviderHostKey.ConfigurationKey(Idaho)] = idahoKey;
            builder.Builder.Configuration[ProviderHostKey.ConfigurationKey(Utah)] = utahKey;
            builder.AddIbi511().AddIbi511();
        });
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

        public HttpClient CreateClient(string name) => new(CreateHandler(this));

        private static ScriptedHttpHandler CreateHandler(Upstream upstream) => new((request, ct) =>
        {
            var uri = request.RequestUri!;
            upstream.Requests.Enqueue(uri);
            return upstream.Send(uri, ct);
        });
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
        public Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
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
