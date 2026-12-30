using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Mountains;
using TayOs.Provider.AvalancheCanada;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AvalancheCanadaTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AResortInTheForecastPolygonShowsTheOfficialHighestRatingAndBothCredits()
    {
        // Arrange
        using var http = new ForecastHandler();
        await using var host = CreateHost(http);
        var feature = await BindAsync(host, enabled: true);

        // Act
        var reports = await feature.ReadAsync(default);

        // Assert
        var report = Assert.Single(reports);
        Assert.Equal("Fixture Range", report.Zone);
        Assert.Equal("Parks Canada", report.Center);
        Assert.Equal(new("Avalanche Canada", new("https://avalanche.ca/")), report.Credit);
        Assert.Equal("https://avalanche.ca/en/forecasts/fixture-report_area", report.Forecast.AbsoluteUri);
        Assert.Equal(AvalancheDangerLevel.Considerable, report.Level);
        Assert.True(report.IsAreaHighestRating);
        Assert.True(report.IsCurrent(Now));
        Assert.Equal(Now.AddHours(-1), report.ValidFrom);
        Assert.Equal(Now.AddHours(3), report.ValidTo);
    }

    [Fact]
    public async Task AResortInsideTheBoundingBoxButInAPolygonHoleGetsNoForecast()
    {
        // Arrange
        using var http = new ForecastHandler();
        await using var host = CreateHost(http);
        var feature = await BindAsync(host, enabled: true, latitude: 50.5, longitude: -120.5);

        // Act
        var reports = await feature.ReadAsync(default);

        // Assert
        Assert.Empty(reports);
        Assert.Equal(3, http.Requests);
    }

    [Theory]
    [InlineData("fixture-report_area", "2026-12-30T23:00:00Z", "earlyseason")]
    [InlineData("fixture-report_area", "2026-12-30T23:00:00Z", "3")]
    [InlineData("fixture-report_area", "9999-12-31T00:00:00Z", "considerable")]
    [InlineData("fixture-report_area", "2026-12-30T18:00:00Z", "considerable")]
    [InlineData("different-report_area", "2026-12-30T23:00:00Z", "considerable")]
    public async Task AnUnratedOrUnverifiedForecastKeepsItsLinkWithoutShowingADangerRating(
        string productId, string expires, string highest)
    {
        // Arrange
        using var http = new ForecastHandler(productId, expires, highest);
        await using var host = CreateHost(http);
        var feature = await BindAsync(host, enabled: true);

        // Act
        var report = Assert.Single(await feature.ReadAsync(default));

        // Assert
        Assert.Equal(AvalancheDangerLevel.NoRating, report.Level);
        Assert.Equal("https://avalanche.ca/en/forecasts/fixture-report_area", report.Forecast.AbsoluteUri);
    }

    [Fact]
    public async Task AnExpiredForecastIsStaleAtTheProductExpiryEvenWithAnOpenEndedMapIcon()
    {
        // Arrange
        using var http = new ForecastHandler(expires: "2026-12-30T20:00:00Z");
        await using var host = CreateHost(http);
        var feature = await BindAsync(host, enabled: true);

        // Act
        var report = Assert.Single(await feature.ReadAsync(default));

        // Assert
        Assert.True(report.IsStale(Now));
        Assert.False(report.IsCurrent(Now));
    }

    [Fact]
    public async Task OwnersWhoHaveNotOptedInDoNotFetchThePublicFeeds()
    {
        // Arrange
        using var http = new ForecastHandler();
        await using var host = CreateHost(http);
        var feature = await BindAsync(host, enabled: false);

        // Act
        var reports = await feature.ReadAsync(default);

        // Assert
        Assert.Empty(reports);
        Assert.Equal(0, http.Requests);
    }

    [Fact]
    public async Task AnOwnersResortsShareOneOptInReadUntilTheirProviderChoicesChange()
    {
        // Arrange
        using var http = new ForecastHandler();
        await using var host = CreateHost(http);
        var choices = Substitute.For<IUserProviders>();
        choices.IsEnabledAsync("avalanche-canada", Arg.Any<CancellationToken>()).Returns(true, false);
        var user = await host.OpenUserAsync(seed: features => features.Set(choices));
        var first = await BindAsync(user, 50.2, -120.2);
        var second = await BindAsync(user, 50.25, -120.25);
        await Task.WhenAll(first.ReadAsync(default), second.ReadAsync(default));

        // Act
        host.Changes.Publish(user.Id, IUserProviders.Changed);
        var afterOptOut = await Task.WhenAll(first.ReadAsync(default), second.ReadAsync(default));

        // Assert
        Assert.All(afterOptOut, Assert.Empty);
        await choices.Received(2).IsEnabledAsync("avalanche-canada", Arg.Any<CancellationToken>());
    }

    private static TayOsTestHost CreateHost(ForecastHandler http) =>
        new TayOsTestHost().With<TimeProvider>(new FakeTimeProvider(Now)).Configure(builder =>
        {
            builder.AddAvalancheCanada();
            builder.Builder.Services.AddHttpClient("avalanche-canada").ConfigurePrimaryHttpMessageHandler(() => http);
        });

    private static async Task<IAvalancheDangerFeature> BindAsync(TayOsTestHost host, bool enabled, double latitude = 50.2, double longitude = -120.2)
    {
        var choices = Substitute.For<IUserProviders>();
        choices.IsEnabledAsync("avalanche-canada", Arg.Any<CancellationToken>()).Returns(enabled);
        var user = await host.OpenUserAsync(seed: features => features.Set(choices));
        return await BindAsync(user, latitude, longitude);
    }

    private static async Task<IAvalancheDangerFeature> BindAsync(TayOsTestHost.OpenedUser user, double latitude, double longitude)
    {
        var resort = new Resort(latitude, longitude);
        await user.Services.GetRequiredService<IFeatureChain<ISkiResortFeatureContext>>()
            .AddFeaturesAsync(new Context(resort, user.Services, user), default);
        return Assert.Single(resort.Features.GetAll<IAvalancheDangerFeature>());
    }

    private sealed record Resort(double Latitude, double Longitude) : ISkiResort
    {
        public long Id => 1;
        public string Name => "Fixture Resort";
        public double? Elevation => null;
        public Uri? Link => null;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed record Context(ISkiResort Host, IServiceProvider Services, ITayOsUser User) : ISkiResortFeatureContext;

    private sealed class ForecastHandler(string productId = "fixture-report_area", string expires = "2026-12-30T23:00:00Z",
        string highest = "considerable") : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var body = request.RequestUri?.AbsoluteUri switch
            {
                "https://api.avalanche.ca/forecasts/en/areas" => """
                    {"type":"FeatureCollection","features":[{"type":"Feature","id":"area","bbox":[-121,50,-120,51],
                      "geometry":{"type":"MultiPolygon","coordinates":[[
                        [[-121,50],[-120,50],[-120,51],[-121,51],[-121,50]],
                        [[-120.7,50.3],[-120.3,50.3],[-120.3,50.7],[-120.7,50.7],[-120.7,50.3]]
                      ]]}}]}
                    """,
                "https://api.avalanche.ca/forecasts/en/metadata" => $$$"""
                    [{"area":{"id":"area","name":"Fixture Range"},
                      "product":{"id":"fixture-report_area","slug":"fixture-report_area","type":"avalancheforecast"},
                      "owner":{"value":"parks-test","display":"Parks Canada","isExternal":false},
                      "highestDanger":{"value":"{{{highest}}}"},
                      "icons":[{"type":"ratings","from":"0001-01-01T00:00:00Z","to":"9999-12-31T00:00:00Z","ratings":{"alp":"high"}}],
                      "url":"https://avalanche.ca/en/forecasts/fixture-report_area"}]
                    """,
                "https://api.avalanche.ca/forecasts/en/products" => $$$"""
                    [{"id":"{{{productId}}}","area":{"id":"area"},
                      "report":{"dateIssued":"2026-12-30T19:00:00Z","validUntil":"{{{expires}}}",
                        "terrainAndTravelAdvice":"Not part of the resort report."}}]
                    """,
                _ => throw new InvalidOperationException($"Unexpected fixture request: {request.RequestUri}"),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
