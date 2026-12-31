using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Ski;

[Trait("Category", "Unit")]
public sealed class SkiTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly DateTimeOffset Today = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("forecast", "15 cm new snow in the next 24 h")]
    [InlineData("depth", "24 h snow depth gain: 15 cm")]
    [InlineData("avalanche", "Avalanche danger considerable")]
    [InlineData("restriction", "Stevens Pass restricted (Eastbound)")]
    [InlineData("closure", "Stevens Pass closed")]
    public async Task TodayHighlightsEachNotableCondition(string trigger, string expected)
    {
        // Arrange
        var resort = Resort(1, "Crystal Mountain", null, null);
        AddTodayTrigger(resort, trigger);
        var inputs = new SkiInputsFake { Unit = SkiElevationUnit.Metres, Resorts = { resort } };
        await using var context = CreateContext(inputs);

        // Act
        var today = RenderTodayContribution(context);

        // Assert
        var link = Assert.Single(today.FindAll(".ski-today li a"));
        Assert.Equal($"Crystal Mountain: {expected}", link.TextContent);
        Assert.Equal("./ski", link.GetAttribute("href"));
    }

    [Fact]
    public async Task TodayLinksAHighlightedAreaHighestRatingToTheForecastAndCreditsTheIssuer()
    {
        // Arrange
        var resort = Resort(1, "Fixture Resort", null, null);
        var forecast = new Uri("https://center.example/forecasts/summit");
        resort.Features.AddKeyed<IAvalancheDangerFeature>("fixture", new Danger(new("Summit Zone", "Issuing Partner",
            AvalancheDangerLevel.High, Today.AddHours(-1), Today.AddHours(1), null, forecast,
            new("Fixture Source", new("https://source.example/"))) { IsAreaHighestRating = true }));
        await using var context = CreateContext(new SkiInputsFake { Resorts = { resort } });

        // Act
        var today = RenderTodayContribution(context);

        // Assert
        var highlight = today.Find(".ski-today li");
        Assert.Contains("Highest avalanche rating for the area: high", highlight.TextContent);
        Assert.Contains("Issuing Partner", highlight.TextContent);
        Assert.Equal(forecast.AbsoluteUri, today.Find("a[href*='/forecasts/']").GetAttribute("href"));
        Assert.Contains("Fixture Source", highlight.TextContent);
    }

    [Fact]
    public async Task TodayCombinesTriggersIntoOneLinePerResortInOwnerUnits()
    {
        // Arrange
        var resort = Resort(1, "Crystal Mountain", null, null);
        foreach (var trigger in new[] { "forecast", "depth", "avalanche", "closure" })
            AddTodayTrigger(resort, trigger);
        var second = Resort(3, "Whistler", null, null);
        AddTodayTrigger(second, "forecast");
        var inputs = new SkiInputsFake
        {
            Unit = SkiElevationUnit.Feet,
            Resorts = { resort, Resort(2, "No report", null, null), second },
        };
        await using var context = CreateContext(inputs);

        // Act
        var today = RenderTodayContribution(context);

        // Assert
        Assert.Equal([
            "Crystal Mountain: 6 in new snow in the next 24 h · 24 h snow depth gain: 6 in · Avalanche danger considerable · Stevens Pass closed",
            "Whistler: 6 in new snow in the next 24 h",
        ], today.FindAll(".ski-today li").Select(line => line.TextContent));
    }

    [Fact]
    public async Task TodayOmitsMissingBelowThresholdAndNonCurrentReports()
    {
        // Arrange
        var calm = Resort(1, "Calm", null, null);
        calm.Features.Set<ISnowForecastFeature>(new Forecast(new(Today, Today, Today.AddDays(1), 14.99, 50, [], null)));
        var depth = Substitute.For<ISnowDepthFeature>();
        depth.ReadSnowDepthAsync(Arg.Any<CancellationToken>()).Returns(new SnowDepthReport(new(2026, 12, 28), 100, null, 14.99, 40));
        calm.Features.Set(depth);
        calm.Features.AddKeyed<IAvalancheDangerFeature>("moderate", TodayDanger(AvalancheDangerLevel.Moderate));
        calm.Features.AddKeyed<IAvalancheDangerFeature>("expired", TodayDanger(AvalancheDangerLevel.High, end: Today));
        calm.Features.AddKeyed<IAvalancheDangerFeature>("future", TodayDanger(AvalancheDangerLevel.Extreme, start: Today.AddHours(1)));
        var roads = Substitute.For<IPassConditionsFeature>();
        roads.ReadAsync(Arg.Any<CancellationToken>()).Returns(new PassConditionsReport([
            TodayPass(PassRestrictionKind.None), TodayPass(PassRestrictionKind.Closed) with { IsStale = true },
        ]));
        calm.Features.Set(roads);
        var expired = Resort(2, "Expired", null, null);
        expired.Features.Set<ISnowForecastFeature>(new Forecast(new(Today.AddDays(-1), Today.AddDays(-1), Today, 50, null, [], null)));
        await using var context = CreateContext(new SkiInputsFake { Resorts = { calm, expired, Resort(3, "No features", null, null) } });

        // Act
        var today = RenderTodayContribution(context);

        // Assert
        Assert.Empty(today.FindAll(".ski-today"));
    }

    [Fact]
    public async Task TodayIgnoresOffAndUnavailableFeaturesWithoutHidingAnIndependentTrigger()
    {
        // Arrange
        var resort = Resort(1, "Crystal Mountain", null, null);
        var forecast = Substitute.For<ISnowForecastFeature>();
        forecast.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<SnowForecast?>(new SnowForecastUnavailableException()));
        resort.Features.Set(forecast);
        var depth = Substitute.For<ISnowDepthFeature>();
        depth.ReadSnowDepthAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<SnowDepthReport>(new ProviderDisabledException("Station")));
        resort.Features.Set(depth);
        var roads = Substitute.For<IPassConditionsFeature>();
        roads.ReadAsync(Arg.Any<CancellationToken>()).Returns(new PassConditionsReport([]) { SetupServiceIds = ["fixture-pass-conditions"] });
        resort.Features.Set(roads);
        AddTodayTrigger(resort, "avalanche");
        resort.Features.AddKeyed<IAvalancheDangerFeature>("high", TodayDanger(AvalancheDangerLevel.High));
        await using var context = CreateContext(new SkiInputsFake { Resorts = { resort } });

        // Act
        var today = RenderTodayContribution(context);

        // Assert
        Assert.Equal("Crystal Mountain: Avalanche danger high", today.Find(".ski-today li").TextContent);
    }

    [Fact]
    public async Task TodayExpiresAnAvalancheRatingWithoutLeavingThePage()
    {
        // Arrange
        var resort = Resort(1, "Crystal Mountain", null, null);
        resort.Features.AddKeyed<IAvalancheDangerFeature>("fixture", TodayDanger(AvalancheDangerLevel.High, end: Today.AddMinutes(2)));
        await using var context = CreateContext(new SkiInputsFake { Resorts = { resort } });
        var clock = (FakeTimeProvider)context.Services.GetRequiredService<TimeProvider>();
        var today = RenderTodayContribution(context);
        today.WaitForState(() => today.FindAll(".ski-today li").Any(item => item.TextContent.Contains("Avalanche danger high")));

        // Act
        await today.InvokeAsync(() => clock.Advance(TimeSpan.FromMinutes(2)));

        // Assert
        today.WaitForAssertion(() => Assert.Empty(today.FindAll(".ski-today")));
    }

    [Fact]
    public async Task TodayRefreshesPassConditionsWithoutLeavingThePage()
    {
        // Arrange
        var resort = Resort(1, "Crystal Mountain", null, null);
        var roads = Substitute.For<IPassConditionsFeature>();
        roads.ReadAsync(Arg.Any<CancellationToken>()).Returns(new PassConditionsReport([]));
        resort.Features.Set(roads);
        await using var context = CreateContext(new SkiInputsFake { Resorts = { resort } });
        var clock = (FakeTimeProvider)context.Services.GetRequiredService<TimeProvider>();
        var today = RenderTodayContribution(context);
        roads.ReadAsync(Arg.Any<CancellationToken>()).Returns(new PassConditionsReport([TodayPass(PassRestrictionKind.Closed)]));

        // Act
        await today.InvokeAsync(() => clock.Advance(TimeSpan.FromMinutes(10)));

        // Assert
        today.WaitForAssertion(() => Assert.Equal("Crystal Mountain: Stevens Pass closed", today.Find(".ski-today li").TextContent));
    }

    [Theory]
    [InlineData(22)]
    [InlineData(null)]
    public async Task TodayDoesNotHighlightOldOrUndatedSnowDepthGains(int? day)
    {
        // Arrange
        var resort = Resort(1, "Crystal Mountain", null, null);
        var depth = Substitute.For<ISnowDepthFeature>();
        depth.ReadSnowDepthAsync(Arg.Any<CancellationToken>())
            .Returns(new SnowDepthReport(day is { } date ? new(2026, 12, date) : null, 120, null, 40, null));
        resort.Features.Set(depth);
        await using var context = CreateContext(new SkiInputsFake { Resorts = { resort } });

        // Act
        var today = RenderTodayContribution(context);

        // Assert
        Assert.Empty(today.FindAll(".ski-today"));
    }

    [Fact]
    public async Task TodayDoesNotRestoreARemovedResortWhenTheInitialReadFinishesLate()
    {
        // Arrange
        var resort = Resort(1, "Removed", null, null);
        var pending = new TaskCompletionSource<SnowForecast?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forecast = Substitute.For<ISnowForecastFeature>();
        forecast.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.TrySetResult();
            return pending.Task;
        });
        resort.Features.Set(forecast);
        var inputs = new SkiInputsFake { Resorts = { resort } };
        await using var context = CreateContext(inputs);

        var today = RenderTodayContribution(context);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var initialForecastReads = forecast.ReceivedCalls().Count();
        var retained = Resort(2, "Retained", null, null);
        AddTodayTrigger(retained, "forecast");
        inputs.Resorts.Clear();
        inputs.Resorts.Add(retained);
        var changes = context.Services.GetRequiredService<FakeOwnerChanges>();
        await today.InvokeAsync(() => changes.Publish(OwnerId, ISkiResorts.Resort(1)));
        today.WaitForState(() => today.FindAll(".ski-today li").Any(item => item.TextContent.Contains("Retained")));
        var card = today.FindComponent<SkiTodayCard>();
        var renders = card.RenderCount;

        // Act
        pending.SetResult(new(Today, Today, Today.AddDays(1), 50, null, [], null));

        // Assert
        Assert.Equal(1, initialForecastReads);
        card.WaitForState(() => card.RenderCount > renders);
        Assert.Contains("Retained", Assert.Single(today.FindAll(".ski-today li")).TextContent);
    }

    private static IRenderedComponent<PaneControlShell> RenderTodayContribution(BunitContext context) =>
        context.Render<PaneControlShell>(p => p.Add(x => x.Title, "Today")
            .Add(x => x.Context, new PaneViewContext([], null, default, default, OwnerId: OwnerId))
            .Add(x => x.Controls, ((IPaneView)new SkiPaneView()).TodayControls.ToArray()));

    private static void AddTodayTrigger(ISkiResort resort, string trigger)
    {
        switch (trigger)
        {
            case "forecast":
                resort.Features.Set<ISnowForecastFeature>(new Forecast(new(Today, Today, Today.AddDays(1), 15, null, [], null)));
                break;
            case "depth":
                var depth = Substitute.For<ISnowDepthFeature>();
                depth.ReadSnowDepthAsync(Arg.Any<CancellationToken>()).Returns(new SnowDepthReport(new(2026, 12, 28), 100, null, 15, null));
                resort.Features.Set(depth);
                break;
            case "avalanche":
                resort.Features.AddKeyed<IAvalancheDangerFeature>("fixture", TodayDanger(AvalancheDangerLevel.Considerable));
                break;
            case "closure" or "restriction":
                var roads = Substitute.For<IPassConditionsFeature>();
                roads.ReadAsync(Arg.Any<CancellationToken>()).Returns(new PassConditionsReport([
                    TodayPass(trigger == "closure" ? PassRestrictionKind.Closed : PassRestrictionKind.Restricted),
                ]));
                resort.Features.Set(roads);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(trigger));
        }
    }

    private static Danger TodayDanger(AvalancheDangerLevel level, DateTimeOffset? start = null, DateTimeOffset? end = null) =>
        new(new("Summit", "Fixture Center", level, start ?? Today.AddHours(-1), end ?? Today.AddHours(3), null,
            new("https://avalanche.example.test/"), new("Fixture Center", new("https://avalanche.example.test/"))));

    private static MountainPassCondition TodayPass(PassRestrictionKind kind) =>
        new("Stevens Pass", 5, null, null, [new("Eastbound", "Fixture", kind),
            new("Westbound", "Fixture", kind == PassRestrictionKind.Closed ? kind : PassRestrictionKind.None)],
            null, Today, new("https://roads.example.test/"), new("Fixture DOT"));

    [Fact]
    public async Task WithoutResortsThePaneShowsAnEmptyStateThatOpensSettings()
    {
        // Arrange
        await using var context = CreateContext(new SkiInputsFake());

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        var empty = tab.Find("[data-state=ski-empty]");
        Assert.Contains("No ski resorts yet.", empty.TextContent);
        Assert.Equal("./connections/ski-resorts/add", empty.QuerySelector("a")!.GetAttribute("href"));
        Assert.Empty(tab.FindAll(".ski-resort"));
    }

    [Fact]
    public async Task EachSavedResortIsACardWithItsElevationAndConditionsLinkInSavedOrder()
    {
        // Arrange
        var inputs = new SkiInputsFake { Unit = SkiElevationUnit.Feet };
        inputs.Resorts.AddRange([
            Resort(1, "Stevens Pass", 1241, new("https://www.stevenspass.com/conditions")),
            Resort(2, "Crystal Mountain", null, null),
        ]);
        await using var context = CreateContext(inputs);

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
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
    [InlineData(null, true, SkiElevationUnit.Feet)]
    [InlineData(null, false, SkiElevationUnit.Metres)]
    [InlineData(null, null, SkiElevationUnit.Metres)]
    [InlineData(SkiElevationUnit.Metres, true, SkiElevationUnit.Metres)]
    [InlineData(SkiElevationUnit.Feet, false, SkiElevationUnit.Feet)]
    public async Task SkiUsesTheOwnersElevationUnitsBeforeTheBrowserDefault(SkiElevationUnit? choice, bool? customaryUnits,
        SkiElevationUnit expected)
    {
        // Arrange
        var inputs = new SkiInputsFake { Unit = choice, CustomaryUnits = customaryUnits };
        inputs.Resorts.Add(Resort(1, "Stevens Pass", 1241, null));
        await using var context = CreateContext(inputs);
        context.StubPaneShell("ski-resort-1");
        context.ComponentFactories.AddStub<SkiResortCard>();

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(expected, tab.ControlModel<SkiResortCard, SkiResortCardControl>().Unit));
    }

    [Fact]
    public async Task SkiAttachesAFeatureRegionOnlyToResortsThatHaveItsFeature()
    {
        // Arrange
        var inputs = new SkiInputsFake();
        var stevens = Resort(1, "Stevens Pass", null, null);
        stevens.Features.Set(new SnowFeature(42));
        inputs.Resorts.AddRange([stevens, Resort(2, "Crystal Mountain", null, null)]);
        var snow = new SkiResortCardRegion<SnowFeature, SnowRegion>("snow");
        await using var context = CreateContext(inputs, snow);
        context.StubPaneShell("ski-resort-1", "ski-resort-2");
        context.ComponentFactories.AddStub<SkiResortCard>();

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        var cards = tab.FindComponents<Stub<SkiResortCard>>().Select(card => card.Instance.Parameters.Get(component => component.Model)).ToArray();
        Assert.Equal([1L, 2L], cards.Select(card => card.Resort.Id));
        Assert.Same(snow, Assert.Single(cards[0].Regions));
        Assert.Empty(cards[1].Regions);
    }

    [Theory]
    [InlineData(SkiElevationUnit.Feet, "10 in", "3,937 ft")]
    [InlineData(SkiElevationUnit.Metres, "25.4 cm", "1,200 m")]
    public async Task SnowForecastShowsRollingTotalsDailyAmountsAndCredit(SkiElevationUnit unit, string snow, string level)
    {
        // Arrange
        var inputs = new SkiInputsFake { Unit = unit };
        var resort = Resort(1, "Stevens Pass", null, null);
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var days = Enumerable.Range(0, 5)
            .Select(i => new SnowForecastDay(new DateOnly(2026, 12, 29).AddDays(i), i == 2 ? null : i)).ToArray();
        resort.Features.Set<ISnowForecastFeature>(new Forecast(new(now, now, now.AddDays(5), 25.4, null, days, 1200)));
        inputs.Resorts.Add(resort);
        await using var context = CreateContext(inputs, new SkiResortCardRegion<ISnowForecastFeature, SnowForecastRegion>("snow"));

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        Assert.Equal([snow, "Unavailable", level], tab.FindAll(".snow-totals dd").Select(item => item.TextContent));
        Assert.Equal(5, tab.FindAll(".snow-days dd").Count);
        Assert.Equal("Unavailable", tab.FindAll(".snow-days dd")[2].TextContent);
        Assert.Equal("https://weather.example.test/", tab.Find(".snow-source a").GetAttribute("href"));
        Assert.Equal(now.ToString("O"), tab.Find(".snow-source time").GetAttribute("datetime"));
    }

    [Fact]
    public async Task AnUnavailableSnowReportDoesNotLookLikeNoNewSnow()
    {
        // Arrange
        var inputs = new SkiInputsFake();
        var resort = Resort(1, "Stevens Pass", null, null);
        resort.Features.Set<ISnowForecastFeature>(new Forecast(null));
        inputs.Resorts.Add(resort);
        await using var context = CreateContext(inputs, new SkiResortCardRegion<ISnowForecastFeature, SnowForecastRegion>("snow"));

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        Assert.Contains("Snow forecast unavailable.", tab.Find("[data-region=snow]").TextContent);
        Assert.Empty(tab.FindAll(".snow-totals dd"));
    }

    [Fact]
    public async Task ATransientForecastFailureStaysInsideTheCard()
    {
        // Arrange
        var feature = Substitute.For<ISnowForecastFeature>();
        feature.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<SnowForecast?>(new TimeoutException()));
        await using var context = CreateSnowForecastContext(feature);

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        Assert.Contains("Snow forecast unavailable.", tab.Find("[data-region=snow]").TextContent);
        Assert.Equal("Stevens Pass", tab.Find(".ski-resort h3").TextContent.Trim());
        Assert.Equal("https://resort.example.test/", tab.Find(".ski-resort__link").GetAttribute("href"));
    }

    [Theory]
    [InlineData(false, 1, "10 cm")]
    [InlineData(true, 5, "14 cm")]
    public async Task SnowForecastRetriesAfterFailureAndRefreshesSuccessfulReportsWithoutRebinding(
        bool afterRecovery, int minutes, string expected)
    {
        // Arrange
        var feature = Substitute.For<ISnowForecastFeature>();
        feature.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromException<SnowForecast?>(new TimeoutException()),
            _ => Task.FromResult<SnowForecast?>(SnowReport(10)),
            _ => Task.FromResult<SnowForecast?>(SnowReport(14)));
        await using var context = CreateSnowForecastContext(feature);
        var clock = (FakeTimeProvider)context.Services.GetRequiredService<TimeProvider>();
        var tab = context.Render<SkiTab>();
        if (afterRecovery)
        {
            await tab.InvokeAsync(() => clock.Advance(TimeSpan.FromMinutes(1)));
            tab.WaitForState(() => tab.FindAll(".snow-totals dd").Any(total => total.TextContent == "10 cm"));
        }

        // Act
        await tab.InvokeAsync(() => clock.Advance(TimeSpan.FromMinutes(minutes)));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(expected, tab.Find(".snow-totals dd").TextContent));
    }

    [Fact]
    public async Task DisposingTheSnowForecastRegionCancelsItsRefreshToken()
    {
        // Arrange
        var feature = Substitute.For<ISnowForecastFeature>();
        CancellationToken refreshToken = default;
        feature.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult<SnowForecast?>(SnowReport(10)),
            call =>
            {
                refreshToken = call.Arg<CancellationToken>();
                return Task.FromResult<SnowForecast?>(SnowReport(14));
            });
        await using var context = CreateSnowForecastContext(feature);
        var clock = (FakeTimeProvider)context.Services.GetRequiredService<TimeProvider>();
        var tab = context.Render<SkiTab>();
        await tab.InvokeAsync(() => clock.Advance(TimeSpan.FromMinutes(5)));
        tab.WaitForState(() => tab.FindAll(".snow-totals dd").Any(total => total.TextContent == "14 cm"));

        // Act
        await context.DisposeComponentsAsync();

        // Assert
        Assert.True(refreshToken.IsCancellationRequested);
    }

    private static SnowForecast SnowReport(double snow) => new(Today, Today, Today.AddDays(5), snow, 25, [], 1200);

    private static BunitContext CreateSnowForecastContext(ISnowForecastFeature feature)
    {
        var resort = Resort(1, "Stevens Pass", 1241, new("https://resort.example.test/"));
        feature.Credit.Returns(new SnowForecastCredit("Weather Service", new("https://weather.example.test/")));
        resort.Features.Set(feature);
        var inputs = new SkiInputsFake { Unit = SkiElevationUnit.Metres, Resorts = { resort } };
        var context = CreateContext(inputs, new SkiResortCardRegion<ISnowForecastFeature, SnowForecastRegion>("snow"));
        context.Services.GetRequiredService<IPaneFailures>().IsTransient(Arg.Any<Exception>())
            .Returns(call => call.Arg<Exception>() is TimeoutException);
        return context;
    }

    [Fact]
    public async Task TheCardsReloadWhenTheOwnersResortsChange()
    {
        // Arrange
        var inputs = new SkiInputsFake();
        await using var context = CreateContext(inputs);
        context.StubPaneShell("ski-resort-1");
        context.ComponentFactories.AddStub<SkiResortCard>();
        var changes = context.Services.GetRequiredService<FakeOwnerChanges>();
        var tab = context.Render<SkiTab>();
        inputs.Resorts.Add(Resort(1, "Stevens Pass", null, null));

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ISkiResorts.Resort(1)));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("Stevens Pass", tab.ControlModel<SkiResortCard, SkiResortCardControl>().Resort.Name));
        Assert.DoesNotContain(tab.PaneControls(), control => control.Id == "ski-empty");
    }

    [Theory]
    [InlineData(SkiElevationUnit.Feet, new[] { "88 in", "23.8 in", "\u22124 in", "+12 in" }, "Morse Lake station · 5,400 ft · 2.1 mi away · Dec 28")]
    [InlineData(SkiElevationUnit.Metres, new[] { "224 cm", "605 mm", "\u221210 cm", "+30 cm" }, "Morse Lake station · 1,646 m · 3.3 km away · Dec 28")]
    public async Task SnowDepthShowsTheStationsMeasurementsInTheOwnersUnitsWithItsSourceCredit(SkiElevationUnit unit, string[] facts,
        string station)
    {
        // Arrange
        var report = new SnowDepthReport(new(2026, 12, 28), 88 * 2.54, 23.8 * 25.4, -4 * 2.54, 12 * 2.54);
        await using var context = CreateSnowDepthContext(new SnowDepthFake(report), unit);

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        tab.WaitForState(() => tab.FindAll(".ski-snow__facts").Count == 1);
        var region = tab.Find(".ski-resort__region[data-region=snow-depth]");
        Assert.Empty(region.QuerySelectorAll("[data-state=snow-depth-loading]"));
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
        // Arrange
        var report = new SnowDepthReport(new(2026, 12, 28), null, 0, null, null);
        await using var context = CreateSnowDepthContext(new SnowDepthFake(report), SkiElevationUnit.Metres);

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(["Unavailable", "0 mm", "Unavailable", "Unavailable"],
            tab.FindAll("[data-region=snow-depth] dd").Select(value => value.TextContent)));
        Assert.Empty(tab.FindAll("[data-state=snow-depth-loading]"));
    }

    [Fact]
    public async Task ASnowDepthReadThatFailsKeepsTheStationAndCreditAndSaysItsUnavailable()
    {
        // Arrange
        await using var context = CreateSnowDepthContext(new SnowDepthFake(new SnowDepthUnavailableException()), SkiElevationUnit.Metres);

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        tab.WaitForState(() => tab.FindAll("[data-state=snow-depth-unavailable]").Count == 1);
        var region = tab.Find("[data-region=snow-depth]");
        Assert.Empty(region.QuerySelectorAll("[data-state=snow-depth-loading]"));
        Assert.Equal("Snow depth is unavailable right now.", region.QuerySelector("[data-state=snow-depth-unavailable]")!.TextContent);
        Assert.Empty(region.QuerySelectorAll("dd"));
        Assert.StartsWith("Morse Lake station · 1,646 m · 3.3 km away", Normalize(region.QuerySelector(".ski-snow__station")!.TextContent));
        Assert.NotNull(region.QuerySelector(".ski-snow__credit a"));
    }

    [Fact]
    public async Task ASnowDepthProviderTurnedOffAfterLoadingSaysSo()
    {
        // Arrange
        await using var context = CreateSnowDepthContext(new SnowDepthFake(new ProviderDisabledException("USDA NRCS SNOTEL")), SkiElevationUnit.Feet);

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("USDA NRCS SNOTEL isn't available. Check its setup in Connections before trying again.",
            tab.Find("[data-state=snow-depth-unavailable]").TextContent));
        Assert.Empty(tab.FindAll("[data-state=snow-depth-loading]"));
    }

    [Fact]
    public async Task AResortWhoseSnowDepthProviderIsOffLinksToTurnItOn()
    {
        // Arrange
        var inputs = new SkiInputsFake();
        var crystal = Resort(1, "Crystal Mountain", 1341, null);
        crystal.Features.Set<ISnowDepthSetup>(new SnowDepthSetupFake());
        inputs.Resorts.AddRange([crystal, Resort(2, "Whistler", null, null)]);
        await using var context = CreateContext(inputs, new SkiSnowDepthCardRegion(), new SkiSnowDepthSetupCardRegion());

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        var cards = tab.FindAll(".ski-resort");
        var region = Assert.Single(cards[0].QuerySelectorAll(".ski-resort__region"));
        Assert.Equal("snow-depth-setup", region.GetAttribute("data-region"));
        Assert.Equal("Turn on USDA NRCS SNOTEL to see measured snow depth near this resort.",
            region.QuerySelector(".ski-snow-setup__text")!.TextContent);
        var link = region.QuerySelector("a")!;
        Assert.Equal("./connections/ski-resorts/~s~fixture-snow-depth", link.GetAttribute("href"));
        Assert.Equal("Turn on in Connections › Ski resorts", Normalize(link.TextContent));
        Assert.Empty(cards[1].QuerySelectorAll(".ski-resort__region"));
    }

    private sealed class SnowDepthSetupFake : ISnowDepthSetup
    {
        public string ProviderId => "fixture-snow-depth";
        public string ProviderName => "USDA NRCS SNOTEL";
    }

    private static BunitContext CreateSnowDepthContext(SnowDepthFake feature, SkiElevationUnit unit)
    {
        var inputs = new SkiInputsFake { Unit = unit };
        var crystal = Resort(1, "Crystal Mountain", 1341, null);
        crystal.Features.Set<ISnowDepthFeature>(feature);
        inputs.Resorts.Add(crystal);
        return CreateContext(inputs, new SkiSnowDepthCardRegion());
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

    [Theory]
    [InlineData(false, "3 - Considerable", "Fixture Center", true)]
    [InlineData(true, "Highest rating for the area: 3 - Considerable", "Issuing Partner", false)]
    public async Task TheCurrentAvalancheRatingShowsItsScaleAndValidity(bool areaHighest, string rating, string issuer, bool hasWarning)
    {
        // Arrange
        var report = AvalancheReport(areaHighest);
        await using var context = CreateAvalancheContext(report, new FakeTimeProvider(Today));

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        var region = tab.Find(".avalanche-danger");
        Assert.Equal(rating, region.QuerySelector("strong")!.TextContent);
        Assert.Contains($"Summit Zone · {issuer}", region.TextContent);
        Assert.Equal(hasWarning, region.TextContent.Contains("Avalanche warning"));
        Assert.Equal(2, region.QuerySelectorAll("time").Length);
        Assert.NotNull(region.QuerySelector(".avalanche-danger__swatch"));
    }

    [Theory]
    [InlineData(false, "Last rating: 3 - Considerable", "Fixture Center", "Fixture Service")]
    [InlineData(true, "No current rating", "Issuing Partner", "Fixture Source")]
    public async Task AvalancheRatingsExpireInTheOpenPaneButKeepTheForecastLinkAndCredits(
        bool areaHighest, string rating, string issuer, string credit)
    {
        // Arrange
        var report = AvalancheReport(areaHighest);
        var clock = new FakeTimeProvider(Today);
        await using var context = CreateAvalancheContext(report, clock);
        var tab = context.Render<SkiTab>();

        // Act
        clock.Advance(TimeSpan.FromMinutes(1));

        // Assert
        tab.WaitForAssertion(() =>
        {
            var region = tab.Find(".avalanche-danger");
            Assert.Equal(rating, region.QuerySelector("strong")!.TextContent);
            Assert.Contains("Stale forecast", region.TextContent);
            Assert.Equal(!areaHighest, region.TextContent.Contains("Considerable"));
            Assert.DoesNotContain("Avalanche warning", region.TextContent);
            Assert.Null(region.QuerySelector(".avalanche-danger__swatch"));
            Assert.Contains($"Summit Zone · {issuer}", region.TextContent);
            Assert.Contains(credit, region.TextContent);
            Assert.Equal(report.Forecast.AbsoluteUri, region.QuerySelector("a")!.GetAttribute("href"));
        });
    }

    private static AvalancheDanger AvalancheReport(bool areaHighest) =>
        new("Summit Zone", areaHighest ? "Issuing Partner" : "Fixture Center",
            AvalancheDangerLevel.Considerable, Today.AddHours(-1), Today.AddMinutes(1), areaHighest ? null : new(null, null),
            new(areaHighest ? "https://center.example/forecasts/summit" : "https://center.example/forecasts/#/summit"),
            new(areaHighest ? "Fixture Source" : "Fixture Service", new("https://source.example/"))) { IsAreaHighestRating = areaHighest };

    private static BunitContext CreateAvalancheContext(AvalancheDanger report, FakeTimeProvider clock)
    {
        var resort = Resort(1, "Stevens Pass", null, null);
        resort.Features.AddKeyed<IAvalancheDangerFeature>("fixture", new Danger(report));
        var context = CreateContext(new SkiInputsFake { Resorts = { resort } }, new AvalancheDangerRegion());
        context.Services.AddSingleton<TimeProvider>(clock);
        return context;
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
            .AddSingleton<IBrowserLocalePreferences>(new FakeBrowserLocalePreferences(inputs.CustomaryUnits))
            .AddSingleton(failures)
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Today))
            .AddSingleton(new PaneRoutes([new SkiPaneView(), new TayOs.Components.Panes.Settings.ConnectionsPaneView()]))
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
    public async Task AHomepageFallbackIsLabelledAsTheAvalancheCenterSite()
    {
        // Arrange
        await using var context = CreateAvalancheContext(AvalancheWarning(), new FakeTimeProvider(Today));

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
        var region = tab.Find(".avalanche-danger");
        Assert.DoesNotContain("Avalanche warning", region.TextContent);
        var link = region.QuerySelector("a")!;
        Assert.Equal("Avalanche center site", link.TextContent.Trim());
        Assert.Equal("Fixture Center site for Summit Zone", link.GetAttribute("aria-label"));
    }

    [Theory]
    [InlineData(0, 30, true)]
    [InlineData(30, 90, false)]
    public async Task AnAvalancheWarningStartsAndEndsOnItsOwnSchedule(int initialMinutes, int minutesToTransition, bool warningIsActive)
    {
        // Arrange
        var clock = new FakeTimeProvider(Today.AddMinutes(initialMinutes));
        await using var context = CreateAvalancheContext(AvalancheWarning(), clock);
        var tab = context.Render<SkiTab>();
        tab.WaitForState(() => tab.FindAll(".avalanche-danger")
            .Any(region => region.TextContent.Contains("Avalanche warning") != warningIsActive));

        // Act
        clock.Advance(TimeSpan.FromMinutes(minutesToTransition));

        // Assert
        tab.WaitForAssertion(() =>
            Assert.Equal(warningIsActive, tab.Find(".avalanche-danger").TextContent.Contains("Avalanche warning")));
    }

    private static AvalancheDanger AvalancheWarning() =>
        new("Summit Zone", "Fixture Center", AvalancheDangerLevel.NoRating, Today.AddHours(-2), Today.AddHours(10),
            new(Today.AddMinutes(30), Today.AddHours(2)), new("https://center.example/"),
            new("Fixture Service", new("https://source.example/"))) { LinksToCenterSite = true };

    [Fact]
    public async Task AnOptInStoreFailureShowsTheForecastAsUnavailableAndKeepsTheCard()
    {
        // Arrange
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

        // Act
        var tab = context.Render<SkiTab>();

        // Assert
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
        public bool? CustomaryUnits { get; init; }

        public Task<IReadOnlyList<ISkiResort>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ISkiResort>>([.. Resorts]);
        public Task<SkiElevationUnit?> ReadUnitAsync(CancellationToken ct) => Task.FromResult(Unit);
    }
}
