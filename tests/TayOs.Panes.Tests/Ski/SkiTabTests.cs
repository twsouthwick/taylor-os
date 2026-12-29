using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Ski;

[Trait("Category", "Unit")]
public sealed class SkiTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();

    [Fact]
    public async Task WithoutResortsThePaneShowsAnEmptyStateThatOpensSettings()
    {
        await using var context = CreateContext(new SkiInputsFake());

        var tab = context.Render<SkiTab>();

        var empty = tab.Find("[data-state=ski-empty]");
        Assert.Contains("No ski resorts yet.", empty.TextContent);
        Assert.Equal("./settings/connections/ski-resorts/add", empty.QuerySelector("a")!.GetAttribute("href"));
        Assert.Empty(tab.FindAll(".ski-resort"));
    }

    [Fact]
    public async Task EachSavedResortIsACardWithItsElevationAndConditionsLinkInSavedOrder()
    {
        var inputs = new SkiInputsFake { Unit = SkiElevationUnit.Feet };
        inputs.Resorts.AddRange([
            Resort(1, "Stevens Pass", 1241, new("https://www.stevenspass.com/conditions")),
            Resort(2, "Crystal Mountain", null, null),
        ]);
        await using var context = CreateContext(inputs);

        var tab = context.Render<SkiTab>();

        Assert.Equal(["Stevens Pass", "Crystal Mountain"], tab.FindAll(".ski-resort h3").Select(heading => heading.TextContent.Trim()));
        var cards = tab.FindAll(".ski-resort");
        Assert.Equal("Elevation 4,072 ft", cards[0].QuerySelector(".ski-resort__elevation")!.TextContent.Trim());
        var link = cards[0].QuerySelector("a.ski-resort__link")!;
        Assert.Equal("https://www.stevenspass.com/conditions", link.GetAttribute("href"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        Assert.Null(cards[1].QuerySelector(".ski-resort__facts"));
        Assert.Empty(tab.FindAll(".ski-resort__region"));
    }

    [Theory]
    [InlineData(SkiElevationUnit.Metres, "Elevation 1,241 m")]
    [InlineData(SkiElevationUnit.Feet, "Elevation 4,072 ft")]
    public async Task ElevationFollowsTheOwnersUnits(SkiElevationUnit unit, string expected)
    {
        var inputs = new SkiInputsFake { Unit = unit };
        inputs.Resorts.Add(Resort(1, "Stevens Pass", 1241, null));
        await using var context = CreateContext(inputs);

        var tab = context.Render<SkiTab>();

        Assert.Equal(expected, tab.Find(".ski-resort__elevation").TextContent.Trim());
    }

    [Fact]
    public async Task AFeatureRegionRendersOnlyOnResortsThatHaveItsFeature()
    {
        var inputs = new SkiInputsFake();
        var stevens = Resort(1, "Stevens Pass", null, null);
        stevens.Features.Set(new SnowFeature(42));
        inputs.Resorts.AddRange([stevens, Resort(2, "Crystal Mountain", null, null)]);
        await using var context = CreateContext(inputs, new SkiResortCardRegion<SnowFeature, SnowRegion>("snow"));

        var tab = context.Render<SkiTab>();

        var cards = tab.FindAll(".ski-resort");
        var region = Assert.Single(cards[0].QuerySelectorAll(".ski-resort__region"));
        Assert.Equal("snow", region.GetAttribute("data-region"));
        Assert.Equal("42 cm of new snow at Stevens Pass", region.TextContent.Trim());
        Assert.Empty(cards[1].QuerySelectorAll(".ski-resort__region"));
    }

    [Theory]
    [InlineData(SkiElevationUnit.Feet, "10 in", "3,937 ft")]
    [InlineData(SkiElevationUnit.Metres, "25.4 cm", "1,200 m")]
    public async Task SnowForecastShowsRollingTotalsDailyAmountsAndCredit(SkiElevationUnit unit, string snow, string level)
    {
        var inputs = new SkiInputsFake { Unit = unit };
        var resort = Resort(1, "Stevens Pass", null, null);
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var days = Enumerable.Range(0, 5)
            .Select(i => new SnowForecastDay(new DateOnly(2026, 12, 29).AddDays(i), i == 2 ? null : i)).ToArray();
        resort.Features.Set<ISnowForecastFeature>(new Forecast(new(now, now, now.AddDays(5), 25.4, null, days, 1200)));
        inputs.Resorts.Add(resort);
        await using var context = CreateContext(inputs, new SkiResortCardRegion<ISnowForecastFeature, SnowForecastRegion>("snow"));

        var tab = context.Render<SkiTab>();

        Assert.Equal([snow, "Unavailable", level], tab.FindAll(".snow-totals dd").Select(item => item.TextContent));
        Assert.Equal(5, tab.FindAll(".snow-days dd").Count);
        Assert.Equal("Unavailable", tab.FindAll(".snow-days dd")[2].TextContent);
        Assert.Equal("https://weather.example.test/", tab.Find(".snow-source a").GetAttribute("href"));
        Assert.Equal(now.ToString("O"), tab.Find(".snow-source time").GetAttribute("datetime"));
    }

    [Fact]
    public async Task AnUnavailableSnowReportDoesNotLookLikeNoNewSnow()
    {
        var inputs = new SkiInputsFake();
        var resort = Resort(1, "Stevens Pass", null, null);
        resort.Features.Set<ISnowForecastFeature>(new Forecast(null));
        inputs.Resorts.Add(resort);
        await using var context = CreateContext(inputs, new SkiResortCardRegion<ISnowForecastFeature, SnowForecastRegion>("snow"));

        var tab = context.Render<SkiTab>();

        Assert.Contains("Snow forecast unavailable.", tab.Find("[data-region=snow]").TextContent);
        Assert.Empty(tab.FindAll(".snow-totals dd"));
    }

    [Fact]
    public async Task ATransientForecastFailureStaysInsideTheCardAndRetriesWithoutRebinding()
    {
        var inputs = new SkiInputsFake { Unit = SkiElevationUnit.Metres };
        var resort = Resort(1, "Stevens Pass", 1241, new("https://resort.example.test/"));
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var forecast = new SnowForecast(now, now, now.AddDays(5), 10, 25, [], 1200);
        var feature = Substitute.For<ISnowForecastFeature>();
        feature.Credit.Returns(new SnowForecastCredit("Weather Service", new("https://weather.example.test/")));
        var failure = new TimeoutException();
        CancellationToken refreshToken = default;
        feature.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromException<SnowForecast?>(failure),
            _ => Task.FromResult<SnowForecast?>(forecast),
            call =>
            {
                refreshToken = call.Arg<CancellationToken>();
                return Task.FromResult<SnowForecast?>(forecast with { Next24Hours = 14 });
            });
        resort.Features.Set(feature);
        inputs.Resorts.Add(resort);
        await using var context = CreateContext(inputs, new SkiResortCardRegion<ISnowForecastFeature, SnowForecastRegion>("snow"));
        context.Services.GetRequiredService<IPaneFailures>().IsTransient(failure).Returns(true);
        var clock = Assert.IsType<FakeTimeProvider>(context.Services.GetRequiredService<TimeProvider>());

        var tab = context.Render<SkiTab>();
        Assert.Contains("Snow forecast unavailable.", tab.Find("[data-region=snow]").TextContent);
        Assert.Equal("Stevens Pass", tab.Find(".ski-resort h3").TextContent.Trim());
        Assert.Equal("https://resort.example.test/", tab.Find(".ski-resort__link").GetAttribute("href"));

        await tab.InvokeAsync(() => clock.Advance(TimeSpan.FromMinutes(1)));
        tab.WaitForAssertion(() => Assert.Equal("10 cm", tab.Find(".snow-totals dd").TextContent));
        await tab.InvokeAsync(() => clock.Advance(TimeSpan.FromMinutes(5)));
        tab.WaitForAssertion(() => Assert.Equal("14 cm", tab.Find(".snow-totals dd").TextContent));
        await context.DisposeComponentsAsync();
        Assert.True(refreshToken.IsCancellationRequested);
    }

    [Fact]
    public async Task TheCardsReloadWhenTheOwnersResortsChange()
    {
        var inputs = new SkiInputsFake();
        await using var context = CreateContext(inputs);
        var changes = context.Services.GetRequiredService<FakeOwnerChanges>();
        var tab = context.Render<SkiTab>();
        Assert.NotNull(tab.Find("[data-state=ski-empty]"));

        inputs.Resorts.Add(Resort(1, "Stevens Pass", null, null));
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ISkiResorts.Resort(1)));

        tab.WaitForAssertion(() => Assert.Equal("Stevens Pass", tab.Find(".ski-resort h3").TextContent.Trim()));
    }

    [Theory]
    [InlineData(SkiElevationUnit.Feet, new[] { "88 in", "23.8 in", "\u22124 in", "+12 in" }, "Morse Lake station · 5,400 ft · 2.1 mi away · Dec 28")]
    [InlineData(SkiElevationUnit.Metres, new[] { "224 cm", "605 mm", "\u221210 cm", "+30 cm" }, "Morse Lake station · 1,646 m · 3.3 km away · Dec 28")]
    public async Task SnowDepthShowsTheStationsMeasurementsInTheOwnersUnitsWithItsSourceCredit(SkiElevationUnit unit, string[] facts,
        string station)
    {
        var report = new SnowDepthReport(new(2026, 12, 28), 88 * 2.54, 23.8 * 25.4, -4 * 2.54, 12 * 2.54);
        var tab = await RenderSnowDepthAsync(new SnowDepthFake(report), unit);

        var region = tab.Find(".ski-resort__region[data-region=snow-depth]");
        Assert.Equal("Snow depth", region.QuerySelector("h4")!.TextContent);
        Assert.Equal(["On the ground", "Snow water equivalent", "Past 24 hours", "Past 7 days"],
            region.QuerySelectorAll("dt").Select(term => term.TextContent));
        Assert.Equal(facts, region.QuerySelectorAll("dd").Select(value => value.TextContent));
        Assert.Equal(station, Normalize(region.QuerySelector(".ski-snow__station")!.TextContent));
        var credit = region.QuerySelector(".ski-snow__credit a")!;
        Assert.Equal("Data: USDA NRCS SNOTEL (opens the Morse Lake station's page)", Normalize(region.QuerySelector(".ski-snow__credit")!.TextContent));
        Assert.Equal("https://wcc.sc.egov.usda.gov/nwcc/site?sitenum=642", credit.GetAttribute("href"));
        Assert.Equal("noopener noreferrer", credit.GetAttribute("rel"));
    }

    [Fact]
    public async Task MissingSnowMeasurementsShowAsUnavailableNotZero()
    {
        var tab = await RenderSnowDepthAsync(new SnowDepthFake(new SnowDepthReport(new(2026, 12, 28), null, 0, null, null)), SkiElevationUnit.Metres);

        Assert.Equal(["Unavailable", "0 mm", "Unavailable", "Unavailable"],
            tab.FindAll("[data-region=snow-depth] dd").Select(value => value.TextContent));
    }

    [Fact]
    public async Task ASnowDepthReadThatFailsKeepsTheStationAndCreditAndSaysItsUnavailable()
    {
        var tab = await RenderSnowDepthAsync(new SnowDepthFake(new SnowDepthUnavailableException()), SkiElevationUnit.Metres);

        var region = tab.Find("[data-region=snow-depth]");
        Assert.Equal("Snow depth is unavailable right now.", region.QuerySelector("[data-state=snow-depth-unavailable]")!.TextContent);
        Assert.Empty(region.QuerySelectorAll("dd"));
        Assert.StartsWith("Morse Lake station · 1,646 m · 3.3 km away", Normalize(region.QuerySelector(".ski-snow__station")!.TextContent));
        Assert.NotNull(region.QuerySelector(".ski-snow__credit a"));
    }

    [Fact]
    public async Task ASnowDepthProviderTurnedOffAfterLoadingSaysSo()
    {
        var tab = await RenderSnowDepthAsync(new SnowDepthFake(new ProviderDisabledException("USDA NRCS SNOTEL")), SkiElevationUnit.Feet);

        Assert.Equal("USDA NRCS SNOTEL isn't available. Check its setup in Settings under Connections before trying again.",
            tab.Find("[data-state=snow-depth-unavailable]").TextContent);
    }

    [Fact]
    public async Task AResortWhoseSnowDepthProviderIsOffLinksToTurnItOn()
    {
        var inputs = new SkiInputsFake();
        var crystal = Resort(1, "Crystal Mountain", 1341, null);
        crystal.Features.Set<ISnowDepthSetup>(new SnowDepthSetupFake());
        inputs.Resorts.AddRange([crystal, Resort(2, "Whistler", null, null)]);
        await using var context = CreateContext(inputs, new SkiSnowDepthCardRegion(), new SkiSnowDepthSetupCardRegion());

        var tab = context.Render<SkiTab>();

        var cards = tab.FindAll(".ski-resort");
        var region = Assert.Single(cards[0].QuerySelectorAll(".ski-resort__region"));
        Assert.Equal("snow-depth-setup", region.GetAttribute("data-region"));
        Assert.Equal("Turn on USDA NRCS SNOTEL to see measured snow depth near this resort.",
            region.QuerySelector(".ski-snow-setup__text")!.TextContent);
        var link = region.QuerySelector("a")!;
        Assert.Equal("./settings/connections/ski-resorts/~s~fixture-snow-depth", link.GetAttribute("href"));
        Assert.Equal("Turn on in Settings › Connections › Ski resorts", Normalize(link.TextContent));
        Assert.Empty(cards[1].QuerySelectorAll(".ski-resort__region"));
    }

    private sealed class SnowDepthSetupFake : ISnowDepthSetup
    {
        public string ProviderId => "fixture-snow-depth";
        public string ProviderName => "USDA NRCS SNOTEL";
    }

    private static async Task<IRenderedComponent<SkiTab>> RenderSnowDepthAsync(SnowDepthFake feature, SkiElevationUnit unit)
    {
        var inputs = new SkiInputsFake { Unit = unit };
        var crystal = Resort(1, "Crystal Mountain", 1341, null);
        crystal.Features.Set<ISnowDepthFeature>(feature);
        inputs.Resorts.Add(crystal);
        var context = CreateContext(inputs, new SkiSnowDepthCardRegion());
        var tab = context.Render<SkiTab>();
        await Task.Yield();
        tab.WaitForAssertion(() => Assert.Empty(tab.FindAll("[data-state=snow-depth-loading]")));
        return tab;
    }

    private static string Normalize(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private sealed class SnowDepthFake : ISnowDepthFeature
    {
        private readonly SnowDepthReport? _report;
        private readonly Exception? _failure;

        public SnowDepthFake(SnowDepthReport report) => _report = report;
        public SnowDepthFake(Exception failure) => _failure = failure;

        public SnowStation Station { get; } = new("Morse Lake", 5400 * 0.3048, 3308, new("https://wcc.sc.egov.usda.gov/nwcc/site?sitenum=642"));
        public string Attribution => "USDA NRCS SNOTEL";

        public Task<SnowDepthReport> ReadSnowDepthAsync(CancellationToken ct) =>
            _failure is null ? Task.FromResult(_report!) : Task.FromException<SnowDepthReport>(_failure);
    }

    [Fact]
    public async Task AvalancheRatingExpiresWhileThePaneIsOpenAndKeepsTheAuthoritativeLink()
    {
        var inputs = new SkiInputsFake();
        var resort = Resort(1, "Stevens Pass", null, null);
        var now = new DateTimeOffset(2026, 12, 29, 20, 0, 0, TimeSpan.Zero);
        var forecast = new Uri("https://center.example/forecasts/#/summit");
        resort.Features.AddKeyed<IAvalancheDangerFeature>("fixture", new Danger(new("Summit Zone", "Fixture Center",
            AvalancheDangerLevel.Considerable, now.AddHours(-2), now.AddMinutes(1), new(null, null),
            forecast, new("Fixture Service", new("https://source.example/")))));
        inputs.Resorts.Add(resort);
        var clock = new FakeTimeProvider(now);
        await using var context = CreateContext(inputs, new AvalancheDangerRegion());
        context.Services.AddSingleton<TimeProvider>(clock);

        var tab = context.Render<SkiTab>();
        var region = tab.Find("[data-region=avalanche-danger]");
        Assert.Contains("3 - Considerable", region.TextContent);
        Assert.Contains("Summit Zone · Fixture Center", region.TextContent);
        Assert.Contains("Avalanche warning", region.TextContent);
        Assert.Equal(2, region.QuerySelectorAll("time").Length);
        Assert.NotNull(region.QuerySelector(".avalanche-danger__swatch"));

        clock.Advance(TimeSpan.FromMinutes(1));

        tab.WaitForAssertion(() =>
        {
            var expired = tab.Find("[data-region=avalanche-danger]");
            Assert.Contains("Last rating: 3 - Considerable", expired.TextContent);
            Assert.Contains("Stale forecast", expired.TextContent);
            Assert.DoesNotContain("Avalanche warning", expired.TextContent);
            Assert.Null(expired.QuerySelector(".avalanche-danger__swatch"));
            Assert.Equal(forecast.AbsoluteUri, expired.QuerySelector("a")!.GetAttribute("href"));
            Assert.Contains("Fixture Service", expired.TextContent);
        });
    }

    private static TestResort Resort(long id, string name, double? elevation, Uri? link) =>
        new(id, name, 47, -121, elevation, link, new FeatureCollection(), NullChangeToken.Singleton);

    private static BunitContext CreateContext(SkiInputsFake inputs, params ISkiResortCardRegion[] regions)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var failures = Substitute.For<IPaneFailures>();
        var changes = new FakeOwnerChanges(OwnerId);
        context.Services.AddLogging().AddSingleton<ISkiPaneInputs>(inputs)
            .AddSingleton(failures)
            .AddSingleton<TimeProvider>(new FakeTimeProvider())
            .AddSingleton(new PaneRoutes([new SettingsPaneView([new TayOs.Components.Panes.Settings.ConnectionsSection(), new SkiResortsSection()])]))
            .AddSingleton(changes)
            .AddSingleton<IOwnerChanges>(changes);
        foreach (var region in regions)
            context.Services.AddSingleton(region);
        context.AddCurrentUser(OwnerId);
        return context;
    }

    private sealed record TestResort(long Id, string Name, double Latitude, double Longitude, double? Elevation, Uri? Link,
        IFeatureCollection Features, IChangeToken ChangeToken) : ISkiResort;

    [Fact]
    public async Task AWarningFollowsItsOwnDatesAndAHomepageFallbackIsNotCalledTheForecast()
    {
        var inputs = new SkiInputsFake();
        var resort = Resort(1, "Stevens Pass", null, null);
        var now = new DateTimeOffset(2026, 12, 29, 20, 0, 0, TimeSpan.Zero);
        resort.Features.AddKeyed<IAvalancheDangerFeature>("fixture", new Danger(new("Summit Zone", "Fixture Center",
            AvalancheDangerLevel.NoRating, now.AddHours(-2), now.AddHours(10), new(now.AddMinutes(30), now.AddHours(2)),
            new("https://center.example/"), new("Fixture Service", new("https://source.example/"))) { LinksToCenterSite = true }));
        inputs.Resorts.Add(resort);
        var clock = new FakeTimeProvider(now);
        await using var context = CreateContext(inputs, new AvalancheDangerRegion());
        context.Services.AddSingleton<TimeProvider>(clock);

        var tab = context.Render<SkiTab>();
        var region = tab.Find("[data-region=avalanche-danger]");
        Assert.DoesNotContain("Avalanche warning", region.TextContent);
        var link = region.QuerySelector("a")!;
        Assert.Equal("Avalanche center site", link.TextContent.Trim());
        Assert.Equal("Fixture Center site for Summit Zone", link.GetAttribute("aria-label"));

        clock.Advance(TimeSpan.FromMinutes(30));
        tab.WaitForAssertion(() => Assert.Contains("Avalanche warning", tab.Find("[data-region=avalanche-danger]").TextContent));
        clock.Advance(TimeSpan.FromMinutes(90));
        tab.WaitForAssertion(() => Assert.DoesNotContain("Avalanche warning", tab.Find("[data-region=avalanche-danger]").TextContent));
    }

    [Fact]
    public async Task AnOptInStoreFailureShowsTheForecastAsUnavailableAndKeepsTheCard()
    {
        var inputs = new SkiInputsFake();
        var resort = Resort(1, "Stevens Pass", null, null);
        var failing = Substitute.For<IAvalancheDangerFeature>();
        failing.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<IReadOnlyList<AvalancheDanger>>(new TimeoutException()));
        resort.Features.AddKeyed("fixture", failing);
        inputs.Resorts.Add(resort);
        await using var context = CreateContext(inputs, new AvalancheDangerRegion());
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.GetRequiredService<IPaneFailures>().IsTransient(Arg.Any<Exception>())
            .Returns(call => call.Arg<Exception>() is TimeoutException);

        var tab = context.Render<SkiTab>();

        tab.WaitForAssertion(() => Assert.Contains("Avalanche forecast data is temporarily unavailable.",
            tab.Find("[data-region=avalanche-danger]").TextContent));
        Assert.Equal("Stevens Pass", tab.Find(".ski-resort h3").TextContent.Trim());
    }

    private sealed record SnowFeature(int Centimetres);

    private sealed record Danger(AvalancheDanger Forecast) : IAvalancheDangerFeature
    {
        public Task<IReadOnlyList<AvalancheDanger>> ReadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AvalancheDanger>>([Forecast]);
    }

    private sealed class Forecast(SnowForecast? report) : ISnowForecastFeature
    {
        public SnowForecastCredit Credit { get; } = new("Weather Service", new("https://weather.example.test/"));
        public Task<SnowForecast?> ReadAsync(CancellationToken ct) => Task.FromResult(report);
    }

    private sealed class SnowRegion : SkiResortRegionComponent<SnowFeature>
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, $"{Feature.Centimetres} cm of new snow at {Context.Resort.Name}");
    }

    private sealed class SkiInputsFake : ISkiPaneInputs
    {
        public List<ISkiResort> Resorts { get; } = [];
        public SkiElevationUnit? Unit { get; init; }

        public Task<IReadOnlyList<ISkiResort>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ISkiResort>>([.. Resorts]);
        public Task<SkiElevationUnit?> ReadUnitAsync(CancellationToken ct) => Task.FromResult(Unit);
    }
}
