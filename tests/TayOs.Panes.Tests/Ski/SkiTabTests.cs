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
        Assert.Equal("./settings/ski-resorts", empty.QuerySelector("a")!.GetAttribute("href"));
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
            .AddSingleton(new PaneRoutes([new SettingsPaneView([new SkiResortsSection()])]))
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
