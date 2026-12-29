using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Plugins;
using TayOs.Provider.Nrcs;
using TayOs.Services;
using Xunit;

namespace TayOs.Mountains.Tests;

[Trait("Category", "Unit")]
public sealed class SnotelSnowDepthTests
{
    private static readonly string Stations = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "snotel-stations.json"));
    private static readonly string Data = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "snotel-data.json"));
    private const double CmPerInch = 2.54;

    [Fact]
    public async Task AResortGetsItsNearestActiveStationWithItsElevationDistanceAndPage()
    {
        await using var test = new Test();

        var feature = await test.BindAsync(Crystal(elevation: 1341));

        Assert.NotNull(feature);
        Assert.Equal("Morse Lake", feature.Station.Name);
        Assert.Equal(5400 * 0.3048, feature.Station.Elevation, 3);
        Assert.InRange(feature.Station.Distance, 3200, 3400);
        Assert.Equal(new Uri("https://wcc.sc.egov.usda.gov/nwcc/site?sitenum=642"), feature.Station.Link);
        Assert.Equal("USDA NRCS SNOTEL", feature.Attribution);
        var request = Assert.Single(test.Http.Requests);
        Assert.StartsWith("https://wcc.sc.egov.usda.gov/awdbRestApi/services/v1/stations?stationTriplets=*:*:SNTL&activeOnly=true", request);
    }

    [Theory]
    [InlineData(700.0, "Huckleberry Creek")] // Morse Lake is nearer but 946 m higher; Huckleberry Creek is 17 km away and 14 m off.
    [InlineData(3500.0, "Morse Lake")] // No station is within 600 m, so the nearest one wins.
    [InlineData(null, "Morse Lake")]
    public async Task AStationWithin600MetresOfTheResortsElevationIsPreferredWhenOneIsInRange(double? elevation, string expected)
    {
        await using var test = new Test();

        var feature = await test.BindAsync(Crystal(elevation));

        Assert.Equal(expected, feature?.Station.Name);
    }

    [Theory]
    [InlineData(0.2690, true)] // 29.9 km north of the station
    [InlineData(0.2706, false)] // 30.1 km north of the station
    public async Task OnlyResortsWithAStationWithin30KilometresGetTheFeature(double north, bool bound)
    {
        var station = """[{"stationTriplet":"1:WA:SNTL","name":"Only","elevation":4000,"latitude":47.0,"longitude":-121.0,"dataTimeZone":-8.0}]""";
        await using var test = new Test { Http = { StationsBody = station } };

        var feature = await test.BindAsync(Resort(47.0 + north, -121.0, null));

        Assert.Equal(bound, feature is not null);
    }

    [Fact]
    public async Task StationsThatArentValidActiveSnotelStationsAreSkipped()
    {
        // The fixture repeats Morse Lake's location as a COOP station and as a SNOTEL station without an elevation.
        var only = Stations.Replace("\"642:WA:SNTL\"", "\"642:WA:COOP\"", StringComparison.Ordinal);
        await using var test = new Test { Http = { StationsBody = only } };

        var feature = await test.BindAsync(Crystal(elevation: null));

        Assert.Equal("Cayuse Pass", feature?.Station.Name);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "[]")]
    [InlineData(HttpStatusCode.Forbidden, "<html>Forbidden</html>")]
    [InlineData(HttpStatusCode.Found, "")]
    [InlineData(HttpStatusCode.OK, "<html/>")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, """[{"stationTriplet":"642:WA:COOP","name":"x","elevation":1,"latitude":46.9,"longitude":-121.4}]""")]
    public async Task AnUnreadableStationListBuildsTheResortWithoutTheFeature(HttpStatusCode status, string body)
    {
        await using var test = new Test { Http = { StationsStatus = status, StationsBody = body } };

        Assert.Null(await test.BindAsync(Crystal(1341)));
    }

    [Fact]
    public async Task AStationListLargerThanTheLimitIsNotRead()
    {
        await using var test = new Test { Http = { StationsPadding = 8 * 1024 * 1024 } };

        Assert.Null(await test.BindAsync(Crystal(1341)));
    }

    [Fact]
    public async Task ResortsInSnotelsAreaOfferToTurnItOnWithoutAnyRequestUntilTheOwnerDoes()
    {
        await using var test = new Test();
        var crystal = Crystal(1341);
        var whistler = Resort(50.11, -122.95, 1100);
        var owner = new TestUser(enabled: false);

        Assert.Null(await test.BindAsync(crystal, owner));
        Assert.Null(await test.BindAsync(whistler, owner));

        Assert.Equal("USDA NRCS SNOTEL", crystal.Features.Get<ISnowDepthSetup>()?.ProviderName);
        Assert.Null(whistler.Features.Get<ISnowDepthSetup>());
        Assert.Empty(test.Http.Requests);
    }

    [Fact]
    public async Task ResortsOutsideSnotelsAreaGetNothingAndMakeNoRequests()
    {
        await using var test = new Test();
        var whistler = Resort(50.11, -122.95, 1100);

        Assert.Null(await test.BindAsync(whistler));

        Assert.Null(whistler.Features.Get<ISnowDepthSetup>());
        Assert.Empty(test.Http.Requests);
    }

    [Fact]
    public async Task TurningTheProviderOffAfterBindingStopsReadsWithoutARequest()
    {
        await using var test = new Test();
        var owner = new TestUser();
        var feature = (await test.BindAsync(Crystal(1341), owner))!;

        owner.Enabled = false;

        await Assert.ThrowsAsync<ProviderDisabledException>(() => feature.ReadSnowDepthAsync(default));
        Assert.Single(test.Http.Requests);
    }

    [Fact]
    public async Task TheStationListIsRequestedAtMostDailyAcrossOwnersEvenAfterAFailureAndKeepsTheLastGoodCopy()
    {
        await using var test = new Test();

        Assert.NotNull(await test.BindAsync(Crystal(1341), new TestUser()));
        Assert.NotNull(await test.BindAsync(Resort(47.745, -121.089, 1500), new TestUser()));
        test.Clock.Advance(TimeSpan.FromHours(23));
        Assert.NotNull(await test.BindAsync(Crystal(1341)));
        Assert.Equal(1, test.Http.StationRequests);

        test.Clock.Advance(TimeSpan.FromHours(2));
        test.Http.StationsStatus = HttpStatusCode.ServiceUnavailable;
        Assert.Equal("Morse Lake", (await test.BindAsync(Crystal(1341)))?.Station.Name);
        Assert.Equal(2, test.Http.StationRequests);

        // A failure waits the full day rather than retrying on every resort that's built.
        test.Clock.Advance(TimeSpan.FromHours(23));
        Assert.NotNull(await test.BindAsync(Crystal(1341)));
        Assert.Equal(2, test.Http.StationRequests);
        test.Clock.Advance(TimeSpan.FromHours(2));
        test.Http.StationsStatus = HttpStatusCode.OK;
        Assert.NotNull(await test.BindAsync(Crystal(1341)));
        Assert.Equal(3, test.Http.StationRequests);
    }

    [Fact]
    public async Task ReadersShareOneFetchThatContinuesWhenTheFirstReaderStopsWaiting()
    {
        await using var test = new Test();
        var gate = test.Http.Hold();
        using var leaving = new CancellationTokenSource();

        var first = test.BindAsync(Crystal(1341), new TestUser(), leaving.Token);
        var second = test.BindAsync(Crystal(1341), new TestUser());
        await gate.Requested.Task;
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        gate.Release.SetResult();

        Assert.Equal("Morse Lake", (await second)?.Station.Name);
        Assert.Equal(1, test.Http.StationRequests);
    }

    [Fact]
    public async Task TheReportHasTheLatestDaysDepthWaterEquivalentAndChangesInMetricUnits()
    {
        await using var test = new Test();
        var feature = (await test.BindAsync(Crystal(1341)))!;

        var report = await feature.ReadSnowDepthAsync(default);

        Assert.Equal(new DateOnly(2026, 12, 28), report.ObservedOn);
        Assert.Equal(88 * CmPerInch, report.Depth!.Value, 6);
        Assert.Equal(23.8 * 25.4, report.WaterEquivalent!.Value, 6);
        Assert.Equal(-4 * CmPerInch, report.DepthChange24Hours!.Value, 6);
        Assert.Equal(12 * CmPerInch, report.DepthChange7Days!.Value, 6);
        // The station's local day is 29 December at 02:00 PST, so the request covers the eight days before it.
        Assert.Equal("https://wcc.sc.egov.usda.gov/awdbRestApi/services/v1/data?stationTriplets=642:WA:SNTL&elements=SNWD,WTEQ"
            + "&duration=DAILY&beginDate=2026-12-21&endDate=2026-12-29&returnFlags=true", test.Http.Requests[^1]);
    }

    [Theory]
    [InlineData("SNWD", "2026-12-28", "\"qcFlag\": \"V\"", "\"qcFlag\": \"S\"", true)] // Suspect depth
    [InlineData("SNWD", "2026-12-28", "\"value\": 88", "\"value\": null", true)]
    [InlineData("SNWD", "2026-12-28", "\"value\": 88", "\"value\": -2", true)]
    [InlineData("WTEQ", "2026-12-28", "\"qcFlag\": \"V\"", "\"qcFlag\": \"K\"", false)] // Estimated water equivalent
    [InlineData("SNWD", "2026-12-28", "\"qcFlag\": \"V\",", "", true)] // A reading without a flag
    public async Task MissingOrFlaggedLatestValuesAreUnavailableNotZero(string element, string date, string find, string replace, bool depth)
    {
        await using var test = new Test { Http = { DataBody = ChangeValue(Data, element, date, find, replace) } };
        var feature = (await test.BindAsync(Crystal(1341)))!;

        var report = await feature.ReadSnowDepthAsync(default);

        Assert.Equal(new DateOnly(2026, 12, 28), report.ObservedOn);
        if (depth)
        {
            Assert.Null(report.Depth);
            Assert.Null(report.DepthChange24Hours);
            Assert.Null(report.DepthChange7Days);
            Assert.NotNull(report.WaterEquivalent);
        }
        else
        {
            Assert.Null(report.WaterEquivalent);
            Assert.Equal(88 * CmPerInch, report.Depth!.Value, 6);
        }
    }

    [Fact]
    public async Task AChangeIsUnavailableWhenTheEarlierDepthIsMissing()
    {
        await using var test = new Test { Http = { DataBody = ChangeValue(Data, "SNWD", "2026-12-27", "\"qcFlag\": \"V\"", "\"qcFlag\": \"S\"") } };
        var feature = (await test.BindAsync(Crystal(1341)))!;

        var report = await feature.ReadSnowDepthAsync(default);

        Assert.Null(report.DepthChange24Hours);
        Assert.Equal(12 * CmPerInch, report.DepthChange7Days!.Value, 6);
    }

    [Theory]
    [InlineData("\"storedUnitCode\": \"in\"", "\"storedUnitCode\": \"cm\"")]
    [InlineData("\"elementCode\": \"SNWD\"", "\"elementCode\": \"SNOW\"")]
    public async Task DepthInAnUnexpectedUnitOrElementIsUnavailable(string find, string replace)
    {
        // Only the depth element changes; the water equivalent stays readable.
        var water = Data.IndexOf("\"WTEQ\"", StringComparison.Ordinal);
        var body = Data[..water].Replace(find, replace, StringComparison.Ordinal) + Data[water..];
        await using var test = new Test { Http = { DataBody = body } };
        var feature = (await test.BindAsync(Crystal(1341)))!;

        var report = await feature.ReadSnowDepthAsync(default);

        Assert.Null(report.Depth);
        Assert.NotNull(report.WaterEquivalent);
    }

    [Fact]
    public async Task AStationWithoutReadingsHasAnEmptyReport()
    {
        await using var test = new Test { Http = { DataBody = """[{"stationTriplet":"642:WA:SNTL","data":[]}]""" } };
        var feature = (await test.BindAsync(Crystal(1341)))!;

        Assert.Equal(new SnowDepthReport(null, null, null, null, null), await feature.ReadSnowDepthAsync(default));
    }

    [Fact]
    public async Task StationDataIsReadAtMostHourlyAcrossOwnersAndKeepsTheLastGoodReport()
    {
        await using var test = new Test();
        var first = (await test.BindAsync(Crystal(1341), new TestUser()))!;
        var second = (await test.BindAsync(Crystal(1341), new TestUser()))!;

        var report = await first.ReadSnowDepthAsync(default);
        Assert.Equal(report, await second.ReadSnowDepthAsync(default));
        test.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(report, await second.ReadSnowDepthAsync(default));
        Assert.Equal(1, test.Http.DataRequests);

        test.Clock.Advance(TimeSpan.FromMinutes(2));
        test.Http.DataStatus = HttpStatusCode.Forbidden;
        Assert.Equal(report, await first.ReadSnowDepthAsync(default));
        Assert.Equal(2, test.Http.DataRequests);

        // A failure also waits the full hour before the station is requested again.
        test.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(report, await second.ReadSnowDepthAsync(default));
        Assert.Equal(2, test.Http.DataRequests);
        test.Clock.Advance(TimeSpan.FromMinutes(2));
        await second.ReadSnowDepthAsync(default);
        Assert.Equal(3, test.Http.DataRequests);
    }

    [Fact]
    public async Task AResponseWithoutTheStationKeepsItsLastGoodReport()
    {
        await using var test = new Test();
        var feature = (await test.BindAsync(Crystal(1341)))!;
        var report = await feature.ReadSnowDepthAsync(default);

        test.Clock.Advance(TimeSpan.FromHours(2));
        test.Http.DataBody = Data.Replace("642:WA:SNTL", "1085:WA:SNTL", StringComparison.Ordinal);

        Assert.Equal(report, await feature.ReadSnowDepthAsync(default));
        Assert.Equal(2, test.Http.DataRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """[{"stationTriplet":"1085:WA:SNTL","data":[]}]""")]
    public async Task AStationThatHasNeverBeenReadIsUnavailableWhenItsDataCantBeRead(HttpStatusCode status, string body)
    {
        await using var test = new Test { Http = { DataStatus = status, DataBody = body } };
        var feature = (await test.BindAsync(Crystal(1341)))!;

        await Assert.ThrowsAsync<SnowDepthUnavailableException>(() => feature.ReadSnowDepthAsync(default));
    }

    private static string ChangeValue(string data, string element, string date, string find, string replace)
    {
        var start = data.IndexOf($"\"date\": \"{date}\"", data.IndexOf($"\"{element}\"", StringComparison.Ordinal), StringComparison.Ordinal);
        var end = data.IndexOf('}', start);
        var value = data[start..end];
        Assert.Contains(find, value);
        return data[..start] + value.Replace(find, replace, StringComparison.Ordinal) + data[end..];
    }

    private static TestResort Crystal(double? elevation) => Resort(46.935, -121.474, elevation);

    private static TestResort Resort(double latitude, double longitude, double? elevation) =>
        new(1, "Resort", latitude, longitude, elevation, null, new FeatureCollection(), NullChangeToken.Singleton);

    private sealed class Test : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        public Test()
        {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.TayOs.AddMountains().AddNrcs();
            builder.Services.AddLogging().AddSingleton<IHttpClientFactory>(Http).AddSingleton<TimeProvider>(Clock);
            _services = builder.Services.BuildServiceProvider();
        }

        public FakeAwdb Http { get; } = new();
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));

        public async Task<ISnowDepthFeature?> BindAsync(TestResort resort, TestUser? owner = null, CancellationToken ct = default)
        {
            var chain = _services.GetRequiredService<IFeatureChain<ISkiResortFeatureContext>>();
            await chain.AddFeaturesAsync(new Context(resort, _services, owner ?? new TestUser()), ct);
            return resort.Features.Get<ISnowDepthFeature>();
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    private sealed class FakeAwdb : IHttpClientFactory
    {
        public string StationsBody { get; set; } = Stations;
        public HttpStatusCode StationsStatus { get; set; } = HttpStatusCode.OK;
        public int StationsPadding { get; set; }
        public string DataBody { get; set; } = Data;
        public HttpStatusCode DataStatus { get; set; } = HttpStatusCode.OK;
        public List<string> Requests { get; } = [];
        public int StationRequests => Requests.Count(url => url.Contains("/stations?", StringComparison.Ordinal));
        public int DataRequests => Requests.Count(url => url.Contains("/data?", StringComparison.Ordinal));

        private Gate? _gate;

        public HttpClient CreateClient(string name) => new(new Handler(this));

        /// <summary>Holds the next response until the test releases it.</summary>
        public Gate Hold() => _gate = new();

        public sealed class Gate
        {
            public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class Handler(FakeAwdb awdb) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var url = request.RequestUri!.OriginalString;
                awdb.Requests.Add(url);
                if (Interlocked.Exchange(ref awdb._gate, null) is { } gate)
                {
                    gate.Requested.SetResult();
                    await gate.Release.Task.WaitAsync(ct);
                }
                var (status, body) = url.Contains("/stations?", StringComparison.Ordinal)
                    ? (awdb.StationsStatus, awdb.StationsBody + new string(' ', awdb.StationsPadding))
                    : (awdb.DataStatus, awdb.DataBody);
                return new HttpResponseMessage(status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
            }
        }
    }

    private sealed record TestResort(long Id, string Name, double Latitude, double Longitude, double? Elevation, Uri? Link,
        IFeatureCollection Features, IChangeToken ChangeToken) : ISkiResort;

    private sealed record Context(ISkiResort Host, IServiceProvider Services, ITayOsUser User) : ISkiResortFeatureContext;

    private sealed class TestUser(bool enabled = true) : ITayOsUser, IUserProviders
    {
        public bool Enabled { get; set; } = enabled;
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features => field ??= new FeatureCollection { [typeof(IUserProviders)] = this };
        public IChangeToken ChangeToken => NullChangeToken.Singleton;

        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(Enabled && providerId == "nrcs");
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }
}
