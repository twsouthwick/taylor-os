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
          {"properties":{"name":"Summit","center":"Fixture Avalanche Center","timezone":"America/Los_Angeles",
            "link":"https://center.example/forecasts/#/summit","start_date":"2026-12-29T12:00:00",
            "end_date":"2026-12-30T12:00:00","danger":"considerable","danger_level":3,"warning":{"product":"AVW"}},
            "geometry":{"type":"Polygon","coordinates":[[[-123,46],[-121,46],[-121,48],[-123,48],[-123,46]],
              [[-122.5,46.5],[-122,46.5],[-122,47],[-122.5,47],[-122.5,46.5]]]}},
          {"properties":{"name":"Outlying zones","center":"Fixture Avalanche Center","link":"https://center.example/forecasts/outer",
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
        using var fixture = new Fixture();
        var feature = await fixture.BindAsync(new(true), lat, lon);

        var reports = await Assert.IsAssignableFrom<IAvalancheDangerFeature>(feature).ReadAsync(default);

        Assert.Equal(zones, string.Join(",", reports.Select(report => report.Zone)));
    }

    [Fact]
    public async Task ReportUsesTheCentersLocalTimeAndPreservesTheForecastFragment()
    {
        using var fixture = new Fixture();
        var feature = await fixture.BindAsync(new(true));

        var report = Assert.Single(await feature!.ReadAsync(default));
        Assert.Equal(AvalancheDangerLevel.Considerable, report.Level);
        Assert.Equal(Now.AddHours(-1), report.ValidFrom);
        Assert.Equal(Now.AddHours(23), report.ValidTo);
        Assert.True(report.IsCurrent(Now));
        Assert.True(report.HasWarning);
        Assert.Equal("https://center.example/forecasts/#/summit", report.Forecast.AbsoluteUri);
        Assert.Equal("Fixture Avalanche Center", report.Center);
        Assert.Equal("Avalanche.org", report.Credit.Text);
    }

    [Fact]
    public async Task OffSeasonAndMissingDangerAreNotLow()
    {
        using var fixture = new Fixture();
        fixture.Http.Body = Feed.Replace("\"danger\":\"considerable\",", "", StringComparison.Ordinal);
        var feature = await fixture.BindAsync(new(true), 48, -121);

        var reports = await feature!.ReadAsync(default);

        Assert.Equal(2, reports.Count);
        Assert.All(reports, report => Assert.Equal(AvalancheDangerLevel.NoRating, report.Level));
    }

    [Fact]
    public async Task OnlyOptedInOwnersDispatchAndAllOwnersShareBoundedLastGoodRefreshes()
    {
        using var fixture = new Fixture();
        var owner = new Choices(false);
        var first = await fixture.BindAsync(owner);
        var second = await fixture.BindAsync(new(true));

        Assert.True(Assert.Single(fixture.Services.GetServices<IntegrationProvider>()).RequiresSetup);
        Assert.Null(await fixture.BindAsync(new(true), 0, 0));
        Assert.Empty(await first!.ReadAsync(default));
        Assert.Equal(0, fixture.Http.Requests);

        owner.Enabled = true;
        var both = await Task.WhenAll(first.ReadAsync(default), second!.ReadAsync(default));
        Assert.All(both, reports => Assert.Single(reports));
        Assert.Equal(1, fixture.Http.Requests);

        fixture.Http.Body = new string('x', 8 * 1024 * 1024 + 1);
        fixture.Clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Single(await second.ReadAsync(default));
        Assert.Equal(1, fixture.Http.Requests);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(await second.ReadAsync(default));
        Assert.Single(await first.ReadAsync(default));
        Assert.Equal(2, fixture.Http.Requests);
        owner.Enabled = false;
        Assert.Empty(await first.ReadAsync(default));
    }

    [Fact]
    public async Task ACancelledReaderDoesNotCancelTheRefreshSharedWithOtherOwners()
    {
        using var fixture = new Fixture();
        fixture.Http.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await fixture.BindAsync(new(true));
        var second = await fixture.BindAsync(new(true));
        using var caller = new CancellationTokenSource();

        var abandoned = first!.ReadAsync(caller.Token);
        var pending = second!.ReadAsync(default);
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, fixture.Http.Requests);
        fixture.Http.Release.SetResult();
        Assert.Single(await pending);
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

        public async Task<IAvalancheDangerFeature?> BindAsync(Choices choices, double latitude = 47.5, double longitude = -122)
        {
            var user = new User(Guid.NewGuid(), new FeatureCollection());
            user.Features.Set<IUserProviders>(choices);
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
        public string Body { get; set; } = Feed;
        public TaskCompletionSource? Release { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://api.avalanche.org/v2/public/products/map-layer", request.RequestUri!.AbsoluteUri);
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
        public bool Enabled { get; set; } = enabled;
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct)
        {
            Assert.Equal("avalanche-org", providerId);
            return Task.FromResult(Enabled);
        }
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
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
