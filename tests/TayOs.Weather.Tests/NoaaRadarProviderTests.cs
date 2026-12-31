using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Provider.Noaa;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Weather.Tests;

[Trait("Category", "Unit")]
public sealed class NoaaRadarProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReadsTheLatestRegionsFramesOldestFirstWithRoundedCoordinatesOnly()
    {
        // Arrange
        var conus = Enumerable.Range(0, 12).Select(i => Feature(100 + i, Now.AddMinutes(-5 * (11 - i)), "CONUS")).ToList();
        conus.Add(Feature(200, Now.AddMinutes(-2), "CARIB_L2_BREF_QCD"));
        conus.Add(Feature(98, Now.AddMinutes(-5), "CONUS"));
        var clients = new FakeClients { PointFeatures = conus };
        clients.Frames[111] = (HttpStatusCode.OK, Png(visible: true));
        clients.Frames[110] = (HttpStatusCode.OK, Png(visible: false));
        clients.Frames[109] = (HttpStatusCode.ServiceUnavailable, []);
        clients.Frames[108] = (HttpStatusCode.OK, Png(visible: true)[..33]);
        var provider = Provider(clients);

        // Act
        var report = await provider.ReadRadarAsync(45.5234, -122.6812, default);

        // Assert
        Assert.Equal(RadarCoverage.Covered, report.Coverage);
        Assert.Equal(Now, report.RetrievedAt);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => Now.AddMinutes(-5 * (9 - i))), report.Frames.Select(frame => frame.CapturedAt));
        Assert.Equal(RadarFrameState.Precipitation, report.Frames[^1].State);
        Assert.Equal(RadarFrameState.NoPrecipitation, report.Frames[^2].State);
        Assert.Equal([RadarFrameState.Unavailable, RadarFrameState.Unavailable], report.Frames.Skip(6).Take(2).Select(frame => frame.State));
        Assert.Null(report.Frames[^3].Image);
        Assert.NotEqual(ImageKey(report.Frames[^1].Image), ImageKey(report.BaseMap));
        var query = QueryHelpers.ParseQuery(Assert.Single(clients.Requests, uri => uri.AbsolutePath.EndsWith("/query")).Query);
        Assert.Equal("-122.68,45.52", query["geometry"]);
        Assert.Equal("4326", query["inSR"]);
        Assert.DoesNotContain(clients.Requests, uri => uri.Query.Contains("45.5234") || uri.Query.Contains("122.6812"));
        var frame = QueryHelpers.ParseQuery(clients.Requests.First(uri => uri.AbsolutePath.EndsWith("/exportImage")).Query);
        Assert.Equal("600,400", frame["size"]);
        Assert.Contains("\"lockRasterIds\":[", frame["mosaicRule"].ToString());
        Assert.Equal(11, clients.Requests.Count(uri => uri.AbsolutePath.EndsWith("/exportImage") || uri.AbsolutePath.EndsWith("/export")));
    }

    [Fact]
    public async Task AFrameThatFailsToDownloadIsUnavailable()
    {
        // Arrange
        var clients = new FakeClients { PointFeatures = [Feature(1, Now.AddMinutes(-5), "CONUS"), Feature(2, Now, "CONUS")] };
        clients.Frames[2] = (HttpStatusCode.ServiceUnavailable, []);
        var provider = Provider(clients);

        // Act
        var report = await provider.ReadRadarAsync(40, -100, default);

        // Assert
        Assert.Equal(RadarFrameState.Unavailable, report.Frames[^1].State);
    }

    [Fact]
    public async Task AnotherReadReusesDownloadedFramesAndRetriesFailedOnes()
    {
        // Arrange
        var clients = new FakeClients { PointFeatures = [Feature(1, Now.AddMinutes(-5), "CONUS"), Feature(2, Now, "CONUS")] };
        clients.Frames[2] = (HttpStatusCode.ServiceUnavailable, []);
        var provider = Provider(clients);
        var first = await provider.ReadRadarAsync(40, -100, default);
        clients.Frames.Remove(2);
        clients.Requests.Clear();

        // Act
        var second = await provider.ReadRadarAsync(40, -100, default);

        // Assert
        Assert.Equal(RadarFrameState.NoPrecipitation, second.Frames[^1].State);
        Assert.Equal(first.Frames[0].Image, second.Frames[0].Image);
        Assert.Equal(first.BaseMap, second.BaseMap);
        Assert.Equal(["/query", "/exportImage"], clients.Requests.Select(uri => uri.AbsolutePath[uri.AbsolutePath.LastIndexOf('/')..]));
    }

    [Fact]
    public async Task ConcurrentReadsOfTheSameRasterShareOneValidatedDownload()
    {
        // Arrange
        var clients = new FakeClients { PointFeatures = [Feature(1, Now, "CONUS")] };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bytes = Png(visible: true);
        clients.FrameContent = () => new StreamContent(new GatedBody(bytes, started, release));
        using var services = WeatherTestServices.Build(tayOs => tayOs.AddNoaa(), clients, new FakeTimeProvider(Now));
        var provider = new TestWeather(services);

        // Act
        var first = provider.ReadRadarAsync(40, -100, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = provider.ReadRadarAsync(40, -100, default);
        release.SetResult();
        var reports = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Single(clients.Requests, uri => uri.AbsolutePath.EndsWith("/exportImage"));
        Assert.Equal(ImageKey(Assert.Single(reports[0].Frames).Image), ImageKey(Assert.Single(reports[1].Frames).Image));
    }

    [Fact]
    public async Task TheBaseMapIsReadableFromTheCacheByItsKey()
    {
        // Arrange
        using var radar = await CachedRadar.ReadAsync();

        // Act
        var png = radar.Cache.ReadCachedPng(radar.BaseKey);

        // Assert
        Assert.Equal(radar.Bytes, png!.Value.ToArray());
        Assert.Empty(radar.Clients.Requests);
    }

    [Fact]
    public async Task AFrameIsReadableFromTheCacheByItsKey()
    {
        // Arrange
        using var radar = await CachedRadar.ReadAsync();

        // Act
        var png = radar.Cache.ReadCachedPng(radar.FrameKey);

        // Assert
        Assert.NotNull(png);
    }

    [Fact]
    public async Task AnUnknownKeyIsNotCached()
    {
        // Arrange
        using var radar = await CachedRadar.ReadAsync();

        // Act
        var png = radar.Cache.ReadCachedPng(Guid.NewGuid());

        // Assert
        Assert.Null(png);
    }

    [Theory]
    [InlineData(false, 5, false)]
    [InlineData(true, 5, true)]
    [InlineData(true, 24, false)]
    public async Task CachedKeysExpireWithoutFetching(bool baseMap, int hours, bool cached)
    {
        // Arrange
        using var radar = await CachedRadar.ReadAsync();
        radar.Clock.Advance(TimeSpan.FromHours(hours));

        // Act
        var png = radar.Cache.ReadCachedPng(baseMap ? radar.BaseKey : radar.FrameKey);

        // Assert
        Assert.Equal(cached, png is not null);
        Assert.Empty(radar.Clients.Requests);
    }

    [Fact]
    public async Task ImagesRefreshedAfterExpiryGetNewKeys()
    {
        // Arrange
        using var radar = await CachedRadar.ReadAsync();
        radar.Clock.Advance(TimeSpan.FromHours(24));

        // Act
        var refreshed = await radar.Provider.ReadRadarAsync(40, -100, default);

        // Assert
        Assert.NotEqual(radar.BaseKey, ImageKey(refreshed.BaseMap));
        Assert.NotEqual(radar.FrameKey, ImageKey(Assert.Single(refreshed.Frames).Image));
        Assert.Null(radar.Cache.ReadCachedPng(radar.FrameKey));
    }

    [Fact]
    public async Task EmptyPointQueryIsNoCoverageWhileTheServiceHasFrames()
    {
        // Arrange
        var clients = new FakeClients { GlobalFeatures = [Feature(1, Now, "CONUS")] };
        var provider = Provider(clients);

        // Act
        var report = await provider.ReadRadarAsync(49.9, -97.14, default);

        // Assert
        Assert.Equal(RadarCoverage.NotCovered, report.Coverage);
        Assert.Empty(report.Frames);
        Assert.All(clients.Requests, uri => Assert.EndsWith("/query", uri.AbsolutePath));
    }

    [Fact]
    public async Task EmptyPointQueryIsUnavailableWhenTheServiceHasNoFrames()
    {
        // Arrange
        var provider = Provider(new FakeClients());

        // Act & Assert
        await Assert.ThrowsAsync<RadarUnavailableException>(() => provider.ReadRadarAsync(49.9, -97.14, default));
    }

    [Fact]
    public async Task TruncatedBaseMapIsUnavailable()
    {
        // Arrange
        var provider = Provider(new FakeClients { PointFeatures = [Feature(1, Now, "CONUS")], BaseMap = Png(visible: false)[..^12] });

        // Act
        var report = await provider.ReadRadarAsync(40, -100, default);

        // Assert
        Assert.Null(report.BaseMap);
    }

    [Fact]
    public async Task TruncatedBaseMapIsNotCached()
    {
        // Arrange
        var clients = new FakeClients { PointFeatures = [Feature(1, Now, "CONUS")], BaseMap = Png(visible: false)[..^12] };
        var provider = Provider(clients);
        await provider.ReadRadarAsync(40, -100, default);
        clients.BaseMap = null;

        // Act
        var report = await provider.ReadRadarAsync(40, -100, default);

        // Assert
        Assert.NotNull(report.BaseMap);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsOversizedBodiesWithoutBufferingBeyondTheLimit(bool advertiseLength)
    {
        // Arrange
        const int limit = 2 * 1024 * 1024;
        var clients = new FakeClients { PointFeatures = [Feature(1, Now, "CONUS")] };
        using var body = new CountingBody(Png(visible: true, pngLength: limit + 8192));
        clients.FrameContent = () => new StreamContent(body) { Headers = { ContentLength = advertiseLength ? body.Length : null } };
        var provider = Provider(clients);

        // Act
        var report = await provider.ReadRadarAsync(40, -100, default);

        // Assert
        var frame = Assert.Single(report.Frames);
        Assert.Equal(RadarFrameState.Unavailable, frame.State);
        Assert.Null(frame.Image);
        Assert.Equal(advertiseLength ? 0 : limit + 1, body.BytesRead);
    }

    [Fact]
    public async Task AcceptsAnUnadvertisedBodyAtTheLimitWithSplitImageData()
    {
        // Arrange
        var bytes = Png(visible: true, pngLength: 2 * 1024 * 1024);
        using var body = new CountingBody(bytes);
        var clients = new FakeClients
        {
            PointFeatures = [Feature(1, Now, "CONUS")],
            FrameContent = () => new StreamContent(body),
        };
        using var services = WeatherTestServices.Build(tayOs => tayOs.AddNoaa(), clients, new FakeTimeProvider(Now));
        var provider = new TestWeather(services);

        // Act
        var report = await provider.ReadRadarAsync(40, -100, default);

        // Assert
        var frame = Assert.Single(report.Frames);
        Assert.Equal(RadarFrameState.Precipitation, frame.State);
        Assert.Equal(bytes, services.GetRequiredService<IRadarImageReader>().ReadCachedPng(ImageKey(frame.Image))!.Value.ToArray());
    }

    [Fact]
    public async Task StalledImageBodyIsUnavailableWhenDownloadTimesOut()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        using var body = new StalledBody();
        var clients = new FakeClients
        {
            PointFeatures = [Feature(1, Now, "CONUS")],
            FrameContent = () => new StreamContent(body),
        };
        var provider = Provider(clients, clock);

        // Act
        var reading = provider.ReadRadarAsync(40, -100, default);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(10));
        var report = await reading.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(RadarFrameState.Unavailable, Assert.Single(report.Frames).State);
    }

    [Theory]
    [InlineData("bad filter")]
    [InlineData("short scanline")]
    [InlineData("extra scanline data")]
    public async Task RejectsMalformedScanlinesAfterAVisiblePixel(string fault)
    {
        // Arrange
        var clients = new FakeClients { PointFeatures = [Feature(1, Now, "CONUS")] };
        clients.Frames[1] = (HttpStatusCode.OK, Png(visible: true, fault: fault));
        var provider = Provider(clients);

        // Act
        var report = await provider.ReadRadarAsync(40, -100, default);

        // Assert
        var frame = Assert.Single(report.Frames);
        Assert.Equal(RadarFrameState.Unavailable, frame.State);
        Assert.Null(frame.Image);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}")]
    [InlineData(HttpStatusCode.OK, """{"error":{"code":500}}""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task CatalogFailuresAreUnavailable(HttpStatusCode status, string body)
    {
        // Arrange
        var provider = Provider(new FakeClients { QueryStatus = status, QueryBody = body });

        // Act & Assert
        await Assert.ThrowsAsync<RadarUnavailableException>(() => provider.ReadRadarAsync(40, -100, default));
    }

    /// <summary>A radar read of one visible frame, with the frame and base map cached and the request log cleared.</summary>
    private sealed class CachedRadar : IDisposable
    {
        private readonly ServiceProvider _services;

        private CachedRadar(ServiceProvider services, FakeClients clients, FakeTimeProvider clock, byte[] bytes)
        {
            _services = services;
            Clients = clients;
            Clock = clock;
            Bytes = bytes;
            Provider = new TestWeather(services);
            Cache = services.GetRequiredService<IRadarImageReader>();
        }

        public FakeClients Clients { get; }
        public FakeTimeProvider Clock { get; }
        public byte[] Bytes { get; }
        public TestWeather Provider { get; }
        public IRadarImageReader Cache { get; }
        public Guid FrameKey { get; private set; }
        public Guid BaseKey { get; private set; }

        public static async Task<CachedRadar> ReadAsync()
        {
            var clock = new FakeTimeProvider(Now);
            var bytes = Png(visible: true);
            var clients = new FakeClients { PointFeatures = [Feature(1, Now, "CONUS")], BaseMap = bytes };
            var radar = new CachedRadar(WeatherTestServices.Build(tayOs => tayOs.AddNoaa(), clients, clock), clients, clock, bytes);
            var report = await radar.Provider.ReadRadarAsync(40, -100, default);
            radar.FrameKey = ImageKey(Assert.Single(report.Frames).Image);
            radar.BaseKey = ImageKey(report.BaseMap);
            clients.Requests.Clear();
            return radar;
        }

        public void Dispose() => _services.Dispose();
    }

    private static TestWeather Provider(FakeClients clients, TimeProvider? clock = null) =>
        WeatherTestServices.Resolve(tayOs => tayOs.AddNoaa(), clients, clock ?? new FakeTimeProvider(Now));

    private static Guid ImageKey(string? url)
    {
        var prefix = IRadarImageReader.RoutePrefix + "/";
        Assert.StartsWith(prefix, url);
        return Guid.ParseExact(url![prefix.Length..], "D");
    }

    private static object Feature(long id, DateTimeOffset time, string region) => new
    {
        attributes = new { objectid = id, idp_validtime = time.ToUnixTimeMilliseconds(), name = $"{region}_L2_BREF_QCD_{id}" },
    };

    /// <summary>A 600 × 400 RGBA PNG, transparent except for one opaque pixel when <paramref name="visible"/>.</summary>
    private static byte[] Png(bool visible, string? fault = null, int? pngLength = null)
    {
        const int stride = 1 + RadarReport.Width * 4;
        var raw = new byte[RadarReport.Height * stride + (fault == "extra scanline data" ? 1 : 0)];
        if (visible)
        {
            raw[200 * stride] = 2;
            raw[200 * stride + 1 + 300 * 4 + 3] = 255;
        }
        if (fault == "bad filter") raw[(RadarReport.Height - 1) * stride] = 5;
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw.AsSpan(0, raw.Length - (fault == "short scanline" ? 1 : 0)));

        using var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, RadarReport.Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), RadarReport.Height);
        header[8] = 8;
        header[9] = 6;
        Chunk(png, "IHDR", header);
        var data = compressed.ToArray();
        Chunk(png, "IDAT", data.AsSpan(0, 1));
        Chunk(png, "IDAT", []);
        Chunk(png, "IDAT", data.AsSpan(1, data.Length - 2));
        Chunk(png, "IDAT", data.AsSpan(data.Length - 1));
        if (pngLength is { } length) Chunk(png, "tEXt", new byte[length - (int)png.Length - 24]);
        Chunk(png, "IEND", []);
        return png.ToArray();

        static void Chunk(Stream stream, string type, ReadOnlySpan<byte> data)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            stream.Write(length);
            stream.Write(Encoding.ASCII.GetBytes(type));
            stream.Write(data);
            stream.Write(new byte[4]);
        }
    }

    private sealed class CountingBody(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += count;
            return count;
        }
    }

    private sealed class StalledBody : MemoryStream
    {
        public override bool CanSeek => false;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class GatedBody(byte[] bytes, TaskCompletionSource started, TaskCompletionSource release) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class FakeClients : IHttpClientFactory
    {
        public List<object> PointFeatures { get; set; } = [];
        public List<object> GlobalFeatures { get; set; } = [];
        public HttpStatusCode QueryStatus { get; set; } = HttpStatusCode.OK;
        public string? QueryBody { get; set; }
        public Dictionary<long, (HttpStatusCode Status, byte[] Body)> Frames { get; } = [];
        public Func<HttpContent>? FrameContent { get; set; }
        public byte[]? BaseMap { get; set; }
        public List<Uri> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("weather-radar", name);
            return new(CreateFakeHandler(this)) { BaseAddress = new("https://radar.example.test/"), Timeout = TimeSpan.FromSeconds(10) };
        }

        private static ScriptedHttpHandler CreateFakeHandler(FakeClients clients) => new((request, cancellationToken) =>
        {
            var uri = request.RequestUri!;
            lock (clients.Requests) clients.Requests.Add(uri);
            Assert.Empty(request.Headers);
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (uri.AbsolutePath.EndsWith("/query"))
            {
                var features = query.ContainsKey("geometry") ? clients.PointFeatures : clients.GlobalFeatures;
                return Task.FromResult(new HttpResponseMessage(clients.QueryStatus)
                {
                    Content = new StringContent(clients.QueryBody ?? System.Text.Json.JsonSerializer.Serialize(new { features }),
                        Encoding.UTF8, "application/json"),
                });
            }

            var (status, body) = (HttpStatusCode.OK, Png(visible: false));
            HttpContent? content = null;
            if (uri.AbsolutePath.EndsWith("/exportImage"))
            {
                var id = long.Parse(query["mosaicRule"].ToString().Split('[', ']')[1]);
                if (clients.Frames.TryGetValue(id, out var frame)) (status, body) = frame;
                content = clients.FrameContent?.Invoke();
            }
            else if (clients.BaseMap is { } baseMap)
                body = baseMap;
            content ??= new ByteArrayContent(body);
            content.Headers.ContentType = new("image/png");
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        });
    }
}
