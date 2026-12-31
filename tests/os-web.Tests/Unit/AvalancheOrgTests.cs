using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Provider.AvalancheOrg;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AvalancheOrgTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 21, 0, 0, TimeSpan.Zero);
    private const string Feed = """
        {"type":"FeatureCollection","features":[
          {"id":1,"properties":{"name":"Summit","center":"Fixture Avalanche Center","timezone":"America/Los_Angeles",
            "link":"https://center.example/forecasts/#/summit","start_date":"2026-12-29T12:00:00",
            "end_date":"2026-12-30T12:00:00","danger":"considerable","danger_level":3,
            "warning":{"product":"AVW","start_date":"2026-12-29T12:00:00","end_date":"2026-12-29T18:00:00"}},
            "geometry":{"type":"Polygon","coordinates":[[[-123,46],[-121,46],[-121,48],[-123,48],[-123,46]],
              [[-122.5,46.5],[-122,46.5],[-122,47],[-122.5,47],[-122.5,46.5]]]}},
          {"id":2,"properties":{"name":"Outlying zones","center":"Fixture Avalanche Center","link":"https://center.example/forecasts/outer",
            "off_season":true,"danger":"low","danger_level":1,"warning":{"product":null}},
            "geometry":{"type":"MultiPolygon","coordinates":[
              [[[-121,46],[-120,46],[-120,48],[-121,48],[-121,46]]],
              [[[-119,46],[-118,46],[-118,47],[-119,47],[-119,46]]]]}}
        ]}
        """;

    [Theory]
    [InlineData(47.5, -122, "Summit")]
    [InlineData(46.75, -122.5, "Summit")]
    [InlineData(46.75, -122.25, "")]
    [InlineData(48, -121, "Summit,Outlying zones")]
    [InlineData(46.5, -118.5, "Outlying zones")]
    [InlineData(47, -119.5, "")]
    public async Task GeoJsonUsesLongitudeFirstAndIncludesPolygonAndHoleBoundaries(double lat, double lon, string zones)
    {
        // Arrange
        using var fixture = new Fixture();
        var feature = await fixture.BindAsync(new(true), lat, lon);

        // Act
        var reports = await feature!.ReadAsync(default);

        // Assert
        Assert.Equal(zones, string.Join(",", reports.Select(report => report.Zone)));
    }

    [Fact]
    public async Task ReportUsesTheCentersLocalTimeAndPreservesTheForecastFragment()
    {
        // Arrange
        using var fixture = new Fixture();
        var feature = await fixture.BindAsync(new(true));

        // Act
        var reports = await feature!.ReadAsync(default);

        // Assert
        var report = Assert.Single(reports);
        Assert.Equal(AvalancheDangerLevel.Considerable, report.Level);
        Assert.Equal(Now.AddHours(-1), report.ValidFrom);
        Assert.Equal(Now.AddHours(23), report.ValidTo);
        Assert.True(report.IsCurrent(Now));
        Assert.Equal(new AvalancheWarning(Now.AddHours(-1), Now.AddHours(5)), report.Warning);
        Assert.True(report.IsWarningActive(Now));
        Assert.False(report.IsWarningActive(Now.AddHours(5)));
        Assert.True(report.IsCurrent(Now.AddHours(5)));
        Assert.Contains(Now.AddHours(5), report.Transitions);
        Assert.False(report.LinksToCenterSite);
        Assert.Equal("https://center.example/forecasts/#/summit", report.Forecast.AbsoluteUri);
        Assert.Equal("Fixture Avalanche Center", report.Center);
        Assert.Equal("Avalanche.org", report.Credit.Text);
    }

    [Fact]
    public async Task OffSeasonAndMissingDangerAreNotLow()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Http.Body = Feed.Replace("\"danger\":\"considerable\",", "", StringComparison.Ordinal);
        var feature = await fixture.BindAsync(new(true), 48, -121);

        // Act
        var reports = await feature!.ReadAsync(default);

        // Assert
        Assert.Equal(2, reports.Count);
        Assert.All(reports, report => Assert.Equal(AvalancheDangerLevel.NoRating, report.Level));
    }

    [Fact]
    public async Task AZoneWithoutAnHttpsForecastLinksToTheCenterSiteWithoutARating()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Http.Body = Feed.Replace("\"link\":\"https://center.example/forecasts/#/summit\"",
            "\"link\":\"http://center.example/forecasts/#/summit\",\"center_link\":\"https://center.example/\"", StringComparison.Ordinal);
        var feature = await fixture.BindAsync(new(true));

        // Act
        var reports = await feature!.ReadAsync(default);

        // Assert
        var report = Assert.Single(reports);
        Assert.True(report.LinksToCenterSite);
        Assert.Equal("https://center.example/", report.Forecast.AbsoluteUri);
        Assert.Equal(AvalancheDangerLevel.NoRating, report.Level);
    }

    [Fact]
    public async Task AZoneThatFailsValidationKeepsItsLastGoodEntry()
    {
        // Arrange
        using var fixture = new Fixture();
        var feature = await fixture.BindAsync(new(true), 48, -121);
        var initial = await feature!.ReadAsync(default);
        fixture.Http.Body = RenamedOutlyingZonesWithBrokenSummit;
        fixture.Clock.Advance(TimeSpan.FromMinutes(30));

        // Act
        var reports = await feature.ReadAsync(default);

        // Assert
        Assert.Equal(AvalancheDangerLevel.Considerable, initial[0].Level);
        Assert.Equal(["Renamed zones", "Summit"], reports.Select(report => report.Zone).Order());
        Assert.Equal(2, fixture.Http.Requests);
    }

    [Fact]
    public async Task ARejectedZoneWithoutAnIdKeepsTheWholeLastGoodCatalog()
    {
        // Arrange
        using var fixture = new Fixture();
        var feature = await fixture.BindAsync(new(true), 48, -121);
        await feature!.ReadAsync(default);
        fixture.Http.Body = RenamedOutlyingZonesWithBrokenSummit;
        fixture.Clock.Advance(TimeSpan.FromMinutes(30));
        await feature.ReadAsync(default);
        fixture.Http.Body = Feed.Replace("{\"id\":1,", "{", StringComparison.Ordinal)
            .Replace("\"type\":\"Polygon\"", "\"type\":\"Point\"", StringComparison.Ordinal)
            .Replace("Outlying zones", "Third name", StringComparison.Ordinal);
        fixture.Clock.Advance(TimeSpan.FromMinutes(30));

        // Act
        var reports = await feature.ReadAsync(default);

        // Assert
        Assert.Equal(["Renamed zones", "Summit"], reports.Select(report => report.Zone).Order());
        Assert.Equal(3, fixture.Http.Requests);
    }

    [Fact]
    public async Task AnOwnersResortsShareOneOptInRead()
    {
        // Arrange
        using var fixture = new Fixture();
        var (choices, _, first, second) = await BindOwnerResortsAsync(fixture);
        await Task.WhenAll(first.ReadAsync(default), second.ReadAsync(default));

        // Act
        await first.ReadAsync(default);

        // Assert
        Assert.Equal(1, choices.Reads);
        Assert.All(choices.ProviderIds, id => Assert.Equal("avalanche-org", id));
    }

    [Fact]
    public async Task ChangingAnOwnersChoicesRereadsTheOptInForAllTheirResorts()
    {
        // Arrange
        using var fixture = new Fixture();
        var (choices, changes, first, second) = await BindOwnerResortsAsync(fixture);
        await Task.WhenAll(first.ReadAsync(default), second.ReadAsync(default));
        choices.Enabled = false;
        changes.Fire();

        // Act
        var reports = await Task.WhenAll(second.ReadAsync(default), first.ReadAsync(default));

        // Assert
        Assert.All(reports, Assert.Empty);
        Assert.Equal(2, choices.Reads);
        Assert.NotEmpty(changes.Topics);
        Assert.All(changes.Topics, topic => Assert.Equal(IUserProviders.Changed, topic));
    }

    [Fact]
    public void TheProviderRequiresSetup()
    {
        // Arrange
        using var fixture = new Fixture();

        // Act
        var providers = fixture.Services.GetServices<IntegrationProvider>();

        // Assert
        Assert.True(Assert.Single(providers).RequiresSetup);
    }

    [Fact]
    public async Task AResortOutsideEveryForecastRegionGetsNoAvalancheFeature()
    {
        // Arrange
        using var fixture = new Fixture();

        // Act
        var feature = await fixture.BindAsync(new(true), 0, 0);

        // Assert
        Assert.Null(feature);
        Assert.Equal(0, fixture.Http.Requests);
    }

    [Fact]
    public async Task AnOwnerWhoHasNotOptedInReadsNothingWithoutDispatching()
    {
        // Arrange
        using var fixture = new Fixture();
        var owner = new Choices(false);
        var feature = await fixture.BindAsync(owner);

        // Act
        var reports = await feature!.ReadAsync(default);

        // Assert
        Assert.Empty(reports);
        Assert.Equal(0, fixture.Http.Requests);
        Assert.Equal(["avalanche-org"], owner.ProviderIds.Distinct());
    }

    [Fact]
    public async Task OptedInOwnersShareOneRefresh()
    {
        // Arrange
        using var fixture = new Fixture();
        var owner = new Choices(false);
        var first = await fixture.BindAsync(owner);
        var second = await fixture.BindAsync(new(true));
        await first!.ReadAsync(default);
        owner.Enabled = true;

        // Act
        var both = await Task.WhenAll(first.ReadAsync(default), second!.ReadAsync(default));

        // Assert
        Assert.All(both, reports => Assert.Single(reports));
        Assert.Equal(1, fixture.Http.Requests);
        Assert.Equal([FeedUri], fixture.Http.Uris);
    }

    [Fact]
    public async Task AReadWithinTheRefreshIntervalReusesTheLastFetch()
    {
        // Arrange
        using var fixture = new Fixture();
        var first = await fixture.BindAsync(new(true));
        var second = await fixture.BindAsync(new(true));
        await Task.WhenAll(first!.ReadAsync(default), second!.ReadAsync(default));
        fixture.Http.Body = Oversized;
        fixture.Clock.Advance(TimeSpan.FromMinutes(29));

        // Act
        var reports = await second.ReadAsync(default);

        // Assert
        Assert.Single(reports);
        Assert.Equal(1, fixture.Http.Requests);
    }

    [Fact]
    public async Task AnOversizedRefreshKeepsTheLastGoodReportsForEveryOwner()
    {
        // Arrange
        using var fixture = new Fixture();
        var first = await fixture.BindAsync(new(true));
        var second = await fixture.BindAsync(new(true));
        await Task.WhenAll(first!.ReadAsync(default), second!.ReadAsync(default));
        fixture.Http.Body = Oversized;
        fixture.Clock.Advance(TimeSpan.FromMinutes(30));

        // Act
        var both = await Task.WhenAll(second.ReadAsync(default), first.ReadAsync(default));

        // Assert
        Assert.All(both, reports => Assert.Single(reports));
        Assert.Equal(2, fixture.Http.Requests);
        Assert.All(fixture.Http.Uris, uri => Assert.Equal(FeedUri, uri));
    }

    [Fact]
    public async Task AnOwnerWhoOptsOutReadsNothingEvenWhenReportsAreCached()
    {
        // Arrange
        using var fixture = new Fixture();
        var owner = new Choices(true);
        var feature = await fixture.BindAsync(owner);
        await feature!.ReadAsync(default);
        owner.Enabled = false;

        // Act
        var reports = await feature.ReadAsync(default);

        // Assert
        Assert.Empty(reports);
    }

    [Fact]
    public async Task ACancelledReaderDoesNotCancelTheRefreshSharedWithOtherOwners()
    {
        // Arrange
        using var fixture = new Fixture();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Http.Release = release;
        var first = await fixture.BindAsync(new(true));
        var second = await fixture.BindAsync(new(true));
        using var caller = new CancellationTokenSource();
        var abandoned = first!.ReadAsync(caller.Token);
        var pending = second!.ReadAsync(default);

        // Act
        caller.Cancel();
        var cancellation = await Record.ExceptionAsync(() => abandoned);
        var completedBeforeRelease = pending.IsCompleted;
        var requestsBeforeRelease = fixture.Http.Requests;
        release.SetResult();
        var reports = await pending;

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(cancellation);
        Assert.False(completedBeforeRelease);
        Assert.Equal(1, requestsBeforeRelease);
        Assert.Single(reports);
    }

    private const string FeedUri = "https://api.avalanche.org/v2/public/products/map-layer";

    // Summit's geometry breaks while the outlying zones are renamed.
    private static readonly string RenamedOutlyingZonesWithBrokenSummit = Feed
        .Replace("\"type\":\"Polygon\"", "\"type\":\"Point\"", StringComparison.Ordinal)
        .Replace("Outlying zones", "Renamed zones", StringComparison.Ordinal);

    private static readonly string Oversized = new('x', 8 * 1024 * 1024 + 1);

    private static async Task<(Choices Choices, Changes Changes, IAvalancheDangerFeature First, IAvalancheDangerFeature Second)>
        BindOwnerResortsAsync(Fixture fixture)
    {
        var choices = new Choices(true);
        var changes = new Changes();
        var user = new User(Guid.NewGuid(), new FeatureCollection());
        user.Features.Set<IUserProviders>(choices);
        user.Features.Set<IUserChanges>(changes);
        var first = await fixture.BindForAsync(user, 47.5, -122);
        var second = await fixture.BindForAsync(user, 46.5, -118.5);
        return (choices, changes, first!, second!);
    }

    private sealed class Fixture : IDisposable
    {
        public FakeTimeProvider Clock { get; } = new(Now);
        public Handler Http { get; } = new();
        public ServiceProvider Services { get; }

        public Fixture()
        {
            var builder = Host.CreateEmptyApplicationBuilder(new());
            builder.Services.AddLogging().AddSingleton<TimeProvider>(Clock);
            builder.TayOs.AddAvalancheOrg();
            builder.Services.AddHttpClient("avalanche-org").ConfigurePrimaryHttpMessageHandler(() => Http);
            Services = builder.Services.BuildServiceProvider();
        }

        public Task<IAvalancheDangerFeature?> BindAsync(Choices choices, double latitude = 47.5, double longitude = -122)
        {
            var user = new User(Guid.NewGuid(), new FeatureCollection());
            user.Features.Set<IUserProviders>(choices);
            return BindForAsync(user, latitude, longitude);
        }

        public async Task<IAvalancheDangerFeature?> BindForAsync(ITayOsUser user, double latitude, double longitude)
        {
            var resort = new Resort(latitude, longitude, new FeatureCollection());
            await Services.GetRequiredService<IFeatureChain<ISkiResortFeatureContext>>()
                .AddFeaturesAsync(new Context(resort, Services, user), default);
            return resort.Features.GetAll<IAvalancheDangerFeature>().SingleOrDefault();
        }

        public void Dispose()
        {
            Services.Dispose();
            Http.Dispose();
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        private int _requests;
        public int Requests => _requests;
        public ConcurrentQueue<string> Uris { get; } = new();
        public string Body { get; set; } = Feed;
        public TaskCompletionSource? Release { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Enqueue(request.RequestUri!.AbsoluteUri);
            Interlocked.Increment(ref _requests);
            if (Release is { } release)
                await release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Body, Encoding.UTF8, "application/geo+json")
            };
        }
    }

    private sealed class Choices(bool enabled) : IUserProviders
    {
        private int _reads;
        public bool Enabled { get; set; } = enabled;
        public int Reads => _reads;
        public ConcurrentQueue<string> ProviderIds { get; } = new();
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct)
        {
            ProviderIds.Enqueue(providerId);
            Interlocked.Increment(ref _reads);
            return Task.FromResult(Enabled);
        }
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Changes : IUserChanges
    {
        private CancellationTokenSource _source = new();
        public ConcurrentQueue<TayOs.Models.ChangeTopic> Topics { get; } = new();

        public IChangeToken Watch(TayOs.Models.ChangeTopic topic)
        {
            Topics.Enqueue(topic);
            return new CancellationChangeToken(_source.Token);
        }

        public void Fire() => Interlocked.Exchange(ref _source, new()).Cancel();
    }

    private sealed record Resort(double Latitude, double Longitude, IFeatureCollection Features) : ISkiResort
    {
        public long Id => 1;
        public string Name => "Fixture Resort";
        public double? Elevation => null;
        public Uri? Link => null;
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed record User(Guid Id, IFeatureCollection Features) : ITayOsUser
    {
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed record Context(ISkiResort Host, IServiceProvider Services, ITayOsUser User) : ISkiResortFeatureContext;
}
