using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = WeatherFakes.Now;
    private static readonly WeatherLocation Oregon = WeatherFakes.Oregon;
    private static readonly WeatherLocation Maine = WeatherFakes.Maine;
    private static readonly WeatherLocation Leeds = WeatherFakes.Leeds;
    private static readonly WeatherLocation Anchorage = WeatherFakes.Anchorage;
    private static readonly CurrentWeather Estimate = WeatherFakes.Estimate;
    private static readonly TimeSpan RadarFrameInterval = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan RadarLatestHold = TimeSpan.FromSeconds(2);
    private static readonly string LastViewedKey = $"tayos.weather.place.{OwnerId:N}";
    private static readonly IntegrationProvider SearchProvider = new("weather-search", "Fixture search")
    {
        SetupCapabilities = [typeof(TayOs.Weather.IWeatherPlaceSearch)],
    };

    [Fact]
    public async Task SearchSeparatesPlacesThatShareTheSameNameWithoutSavingAnything()
    {
        // Arrange
        var alternate = Maine with { Id = 9, Latitude = 44.123, Longitude = -69.459 };
        var inputs = new WeatherInputsFake
        {
            SearchOverride = () => Task.FromResult<IReadOnlyList<WeatherLocation>>([Oregon, Maine, alternate]),
        };
        await using var context = CreateContext(inputs);
        var tab = RenderSearchControls(context);
        await tab.InvokeAsync(() => SearchModel(tab).QueryChanged.InvokeAsync("Portland"));

        // Act
        await tab.InvokeAsync(() => SearchModel(tab).Submit.InvokeAsync());

        // Assert
        Assert.Equal("Portland", inputs.Query);
        var results = SearchResults(tab);
        Assert.Equal(["Portland", "Portland", "Portland"], results.Results.Select(result => result.City));
        Assert.Equal(["Oregon, United States", "Maine, United States (43.66, -70.26)", "Maine, United States (44.12, -69.46)"],
            results.Results.Select(result => result.Detail));
        Assert.Null(results.Save);
        Assert.Empty(inputs.Places);
    }

    [Fact]
    public async Task SavingASearchResultAddsOnlyTheSelectedPlace()
    {
        // Arrange
        var inputs = new WeatherInputsFake();
        await using var context = CreateContext(inputs);
        var tab = RenderSearchControls(context);
        await tab.InvokeAsync(() => SearchModel(tab).QueryChanged.InvokeAsync("Portland"));
        await tab.InvokeAsync(() => SearchModel(tab).Submit.InvokeAsync());
        await tab.InvokeAsync(() => SearchResults(tab).Select.InvokeAsync(Maine.Id));

        // Act
        await tab.InvokeAsync(() => SearchResults(tab).Save!.Click.InvokeAsync());

        // Assert
        var saved = Assert.Single(inputs.Places);
        Assert.Equal(Maine, saved.Location);
        Assert.True(saved.IsDefault);
        Assert.Empty(inputs.Reads);
        var controls = tab.PaneControls();
        Assert.Equal($"./weather/places/{Maine.Id}",
            Assert.Single(controls.OfType<PaneButtonControl>(), control => control.Id == "weather-read").Button.Href);
        var row = Assert.Single(Assert.Single(controls.OfType<PaneListControl>(), list => list.Id == "weather-saved-places").Rows);
        Assert.Contains(row.Actions!, action => action.Href == $"./connections/weather/{Maine.Id}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSettingsPlaceListPrecedesTheSearchAndUnitControlsWhenThereAreSavedPlaces(bool saved)
    {
        // Arrange
        var inputs = saved ? new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) : new WeatherInputsFake();
        await using var context = CreateContext(inputs);
        context.StubPaneShell();

        // Act
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;

        // Assert
        Assert.Equal(saved ? ["weather-saved-places", "weather-search", "weather-units"] : new[] { "weather-search", "weather-units" },
            tab.PaneControls().Where(control => control.Region == PaneRegion.Main).Select(control => control.Id));
    }

    [Fact]
    public async Task ASecondSaveRequestsRefreshEvenWhenTheDisplayedJobIsStale()
    {
        // Arrange
        var inputs = new WeatherInputsFake { Unit = TemperatureUnit.Fahrenheit };
        var jobs = Substitute.For<IAgentOrchestratorService>();
        var active = Job("refresh", WorkItemStatus.Queued);
        jobs.QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(active, Job("next-refresh", WorkItemStatus.Queued));
        await using var context = CreateContext(inputs, orchestrator: jobs);
        var routed = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather"));
        var tab = routed.Tab;
        await tab.Find("#weather-query").InputAsync("Portland");
        await tab.Find("#weather-query").Closest("form")!.SubmitAsync();
        await tab.FindAll(".weather-result")[0].ClickAsync(new());
        await Button(tab, "Save Portland");
        await Button(tab, "Add another place");
        routed.SetJobs(active with { Status = WorkItemStatus.Running });
        await tab.Find("#weather-query").InputAsync("Portland");
        await tab.Find("#weather-query").Closest("form")!.SubmitAsync();
        await tab.FindAll(".weather-result")[1].ClickAsync(new());

        // Act
        await Button(tab, "Save Portland");

        // Assert
        Assert.DoesNotContain("default", tab.Find("[data-state=weather-place-saved]").TextContent);
        Assert.Equal(Oregon.Id, Assert.Single(inputs.Places, place => place.IsDefault).Location.Id);
        Assert.Equal([Oregon.Id, Maine.Id], inputs.Places.Select(place => place.Location.Id));
        await jobs.Received(2).QueueAsync(Arg.Is<TabWorkRequest>(request => request.Kind == WeatherPaneView.RefreshKind), Arg.Any<CancellationToken>());
        Assert.Equal(TemperatureUnit.Fahrenheit, inputs.Unit);
        Assert.Empty(inputs.Reads);
        Assert.Empty(routed.Navigations);
    }

    [Fact]
    public async Task PlaceSearchNeedsNoProviderChoiceAndDoesNotSaveAPlace()
    {
        // Arrange
        var providers = Substitute.For<IUserProviders>();
        providers.ListAsync(Arg.Any<CancellationToken>()).Returns([new(SearchProvider, false)]);
        var inputs = new WeatherInputsFake();
        await using var context = CreateContext(inputs, providers: providers);
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        await tab.Find("#weather-query").InputAsync("Portland");

        // Act
        await tab.Find("#weather-query").Closest("form")!.SubmitAsync();

        // Assert
        Assert.Empty(tab.FindAll("#weather-search-setup-title"));
        Assert.Single(tab.FindAll("a[href='https://www.geonames.org/']"));
        Assert.Single(tab.FindAll("a[href='https://creativecommons.org/licenses/by/4.0/']"));
        Assert.Empty(await inputs.ListAsync(default));
        await providers.DidNotReceive().SetEnabledAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoRegisteredSearchProviderShowsANeutralNotice()
    {
        var providers = Substitute.For<IUserProviders>();
        providers.ListAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<IntegrationProviderChoice>());
        await using var context = CreateContext(new(), providers: providers);
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        Assert.Equal("Place search isn't available on this server.", tab.Find("[data-state=weather-search-unregistered]").TextContent.Trim());
        Assert.Empty(tab.FindAll("#weather-query, #weather-search-setup-title"));
    }

    [Theory]
    [InlineData(true, "weather-search-error", PaneStateKind.Error)]
    [InlineData(false, "weather-no-results", PaneStateKind.Notice)]
    public async Task AnUnsuccessfulSearchExplainsTheOutcomeAndLeavesSearchAvailable(bool unavailable, string id, PaneStateKind kind)
    {
        // Arrange
        var inputs = new WeatherInputsFake
        {
            SearchOverride = () => unavailable
                ? Task.FromException<IReadOnlyList<WeatherLocation>>(new WeatherUnavailableException())
                : Task.FromResult<IReadOnlyList<WeatherLocation>>([]),
        };
        await using var context = CreateContext(inputs);
        var tab = RenderSearchControls(context);
        await tab.InvokeAsync(() => SearchModel(tab).QueryChanged.InvokeAsync("Portland"));

        // Act
        await tab.InvokeAsync(() => SearchModel(tab).Submit.InvokeAsync());

        // Assert
        var notice = Assert.Single(tab.PaneControls().OfType<PaneStateControl>(), control => control.Region == PaneRegion.Top);
        Assert.Equal((id, kind), (notice.Id, notice.Kind));
        Assert.False(SearchModel(tab).Busy);
    }

    [Fact]
    public async Task SearchRejectsAnIncompleteCityOrPostalCode()
    {
        // Arrange
        var inputs = new WeatherInputsFake();
        await using var context = CreateContext(inputs);
        var tab = RenderSearchControls(context);
        await tab.InvokeAsync(() => SearchModel(tab).QueryChanged.InvokeAsync("P"));

        // Act
        await tab.InvokeAsync(() => SearchModel(tab).Submit.InvokeAsync());

        // Assert
        Assert.Contains("Enter a city or postal code", Assert.Single(tab.PaneControls().OfType<PaneStateControl>(),
            state => state.Id == "weather-write-notice").Text);
        Assert.Null(inputs.Query);
        Assert.Empty(inputs.Places);
    }

    [Fact]
    public async Task AddingAnotherPlaceClearsThePreviousSearchAndFocusesTheQuery()
    {
        // Arrange
        var inputs = new WeatherInputsFake();
        await using var context = CreateContext(inputs);
        var focus = context.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        await tab.Find("#weather-query").InputAsync("Portland");
        await tab.Find("#weather-query").Closest("form")!.SubmitAsync();
        await tab.FindAll(".weather-result")[0].ClickAsync(new());
        await Button(tab, "Save Portland");

        // Act
        await Button(tab, "Add another place");

        // Assert
        Assert.Single(focus.Invocations);
        Assert.Empty(tab.FindAll(".weather-result"));
        Assert.Equal("", tab.Find("#weather-query").GetAttribute("value"));
    }

    [Fact]
    public async Task RefreshQueueFailureDoesNotUndoSave()
    {
        var inputs = new WeatherInputsFake();
        var jobs = Substitute.For<IAgentOrchestratorService>();
        jobs.QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<WorkItemProgress>(new InvalidOperationException()));
        await using var context = CreateContext(inputs, orchestrator: jobs);
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        await tab.Find("#weather-query").InputAsync("Portland");
        await tab.Find("#weather-query").Closest("form")!.SubmitAsync();
        await tab.FindAll(".weather-result")[0].ClickAsync(new());
        await Button(tab, "Save Portland");
        Assert.True(Assert.Single(inputs.Places).IsDefault);
        Assert.Contains("Use Refresh in Weather", tab.Find("[data-state=weather-place-saved]").TextContent);
    }

    [Fact]
    public async Task PendingForecastNeverRendersAnUnavailableTemperature()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        var tab = context.Render<WeatherTab>(p => p.Add(component => component.Context,
            new([Job("refresh", WorkItemStatus.Queued)], null, default, default, OwnerId: OwnerId)));
        Assert.Contains("Loading forecast", tab.Find("[data-state=weather-loading]").TextContent);
        Assert.DoesNotContain("Temperature unavailable", tab.Markup);
        Assert.Empty(inputs.Reads);
        Assert.Equal("Manage places", tab.Find("a[href='./connections/weather']").TextContent.Trim());

        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Weather = WeatherFakes.Report() };
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));
        Assert.NotNull(tab.Find("#weather-conditions-title"));
        Assert.Empty(tab.FindAll("[data-state=weather-loading]"));
    }

    [Fact]
    public async Task OpeningSavedWeatherUsesCachedReadingsBeforeStartingLiveReads()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", true));
        inputs.Latest[Oregon.Id] = new(WeatherFakes.Report(), false, WeatherFakes.Alerts(), false, WeatherFakes.Radar(), false);
        await using var context = CreateContext(inputs);
        var routed = new RoutedWeather(context, WeatherPaneView.Place(Oregon.Id));

        Assert.Contains("Home", routed.Tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.Empty(inputs.Reads);
        Assert.Empty(inputs.AlertReads);
        Assert.Empty(inputs.RadarReads);
    }

    [Fact]
    public async Task PlacesAreTabsWithTheDefaultFirstAndSwitchingShowsEachPlacesOwnWeather()
    {
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false), new(Leeds, null, false), new(Anchorage, null, false))
        {
            ReadOverride = location => Task.FromResult(WeatherFakes.Report(Estimate with { Temperature = location.Id })),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Equal(["Overview", "Home", "Portland", "Leeds", "Anchorage"],
            TabNames(tab));
        Assert.Equal("Home", SelectedTab(tab));
        Assert.Equal("Home (Portland, Oregon, United States), default place", tab.FindAll(".weather-tabs__tab")[1].GetAttribute("aria-label"));
        Assert.Equal([Oregon.Id], inputs.Reads);
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Contains("View weather"));

        await SelectTab(tab, "Leeds");
        Assert.Equal("Leeds", SelectedTab(tab));
        Assert.Equal("3 °C", tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);

        // Each place keeps its readings, so going back doesn't read it again.
        await SelectTab(tab, "Home");
        Assert.Equal("1 °C", tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);
        Assert.Equal([Oregon.Id, Leeds.Id], inputs.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingAPlaceThroughProviderSettingsClearsItsVisibleReadings(bool providerChanged)
    {
        var sample = new WeatherLocation(0, "Sample Weather Place", null, null, 0, 0);
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(sample, null, false));
        inputs.Latest[sample.Id] = PlaceReadings.None with { Weather = WeatherFakes.Report() };
        await using var context = CreateContext(inputs);
        var routed = new RoutedWeather(context, WeatherPaneView.Place(sample.Id));
        var tab = routed.Tab;
        Assert.Equal(sample.City, SelectedTab(tab));
        Assert.Contains(sample.City, tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);

        await inputs.RemoveAsync(sample.Id, default);
        await ReloadAsync(tab, context, providerChanged ? IUserProviders.Changed : IIntegrationProviderFeatures.Changed);

        tab.WaitForAssertion(() =>
        {
            Assert.Empty(TabNames(tab));
            Assert.DoesNotContain(sample.City, tab.Markup);
        });
    }

    [Fact]
    public async Task OnePlaceOpensStraightToItWithoutTabsOrOverviewEvenFromAnOverviewLink()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", false)) { Unit = TemperatureUnit.Fahrenheit };
        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Weather = WeatherFakes.Report() };
        await using var context = CreateContext(inputs);
        var routed = new RoutedWeather(context, WeatherPaneView.Place(Oregon.Id));

        // Act
        routed.Go(new PaneDestination(WeatherPaneView.PaneId));

        // Assert
        var tab = routed.Tab;

        Assert.Empty(tab.FindAll(".weather-tabs"));
        Assert.Empty(tab.FindAll("[aria-labelledby=weather-overview-title]"));
        Assert.Contains("Home", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.Equal("50 °F", tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);
        Assert.Single(tab.FindAll("button[data-action=refresh]"));
        Assert.Empty(inputs.Reads);
        Assert.Empty(routed.Navigations);
    }

    [Fact]
    public async Task SeveralPlacesLeadTheOverviewWithSummariesAboveTheMap()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", false), new SavedWeatherPlace(Leeds, null, false));
        inputs.Latest[Oregon.Id] = PlaceReadings.None with
        {
            Weather = WeatherFakes.Report(Estimate with { Condition = TayOs.Weather.WeatherCondition.Rain }),
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("storm", AlertSeverity.Severe, Now.AddHours(1))),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Equal(["Overview", "Home", "Leeds"], TabNames(tab));
        Assert.Equal("Overview", SelectedTab(tab));
        var overview = tab.Find("[aria-labelledby=weather-overview-title]");
        var parts = overview.QuerySelectorAll(".weather-overview__places, .weather-overview__map").Select(part => part.ClassName!).ToArray();
        Assert.Equal(["weather-overview__places", "weather-overview__map"], parts);
        var home = overview.QuerySelectorAll(".weather-overview__place")[0];
        Assert.Equal("Home (Portland, Oregon, United States)", home.QuerySelector(".weather-overview__place-name")!.TextContent);
        Assert.Equal("10 °C", home.QuerySelector(".weather-overview__temperature")!.TextContent);
        Assert.Equal("Rain", home.QuerySelector(".weather-condition > span")!.TextContent);
        Assert.Equal("! Severe alert", home.QuerySelector(".weather-overview__alert")!.TextContent);
        Assert.Contains("Forecast not loaded yet", overview.QuerySelectorAll(".weather-overview__place")[1].TextContent);
        Assert.Empty(inputs.Reads);

        await home.ClickAsync(new());
        Assert.Equal("Home", SelectedTab(tab));
    }

    [Theory]
    [InlineData(true, null, TemperatureUnit.Fahrenheit)]
    [InlineData(false, null, TemperatureUnit.Celsius)]
    [InlineData(null, null, TemperatureUnit.Celsius)]
    [InlineData(true, TemperatureUnit.Celsius, TemperatureUnit.Celsius)]
    [InlineData(false, TemperatureUnit.Fahrenheit, TemperatureUnit.Fahrenheit)]
    public async Task WeatherUsesTheOwnersUnitsBeforeTheBrowserDefault(bool? customaryUnits, TemperatureUnit? choice, TemperatureUnit expected)
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Unit = choice };
        await using var context = CreateContext(inputs, customaryUnits: customaryUnits);
        context.StubPaneShell("weather-conditions");
        context.ComponentFactories.AddStub<WeatherConditions>();

        // Act
        var tab = Render(context);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(expected, tab.ControlModel<WeatherConditions, WeatherConditionsControl>().Unit));
        Assert.Empty(inputs.UnitWrites);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(TemperatureUnit.Fahrenheit, false)]
    public async Task TheUnitPickerDistinguishesTheBrowserDefaultFromTheSameSavedChoice(TemperatureUnit? choice, bool isDefault)
    {
        // Arrange
        var inputs = new WeatherInputsFake { Unit = choice };
        await using var context = CreateContext(inputs, customaryUnits: true);
        context.StubPaneShell("weather-units");
        context.ComponentFactories.AddStub<WeatherUnitPicker>();

        // Act
        var settings = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;

        // Assert
        settings.WaitForAssertion(() =>
        {
            var model = UnitModel(settings);
            Assert.Equal((TemperatureUnit.Fahrenheit, isDefault), (model.Unit, model.IsDefault));
        });
        Assert.Empty(inputs.UnitWrites);
    }

    [Fact]
    public async Task ChoosingTheDisplayedBrowserDefaultSavesItAsAnOwnerPreference()
    {
        // Arrange
        var inputs = new WeatherInputsFake();
        await using var context = CreateContext(inputs, customaryUnits: true);
        context.StubPaneShell("weather-units");
        context.ComponentFactories.AddStub<WeatherUnitPicker>();
        var settings = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        settings.WaitForState(() => UnitModel(settings).Unit == TemperatureUnit.Fahrenheit);

        // Act
        await settings.InvokeAsync(() => UnitModel(settings).Changed.InvokeAsync(TemperatureUnit.Fahrenheit));

        // Assert
        Assert.Equal([TemperatureUnit.Fahrenheit], inputs.UnitWrites);
        Assert.False(UnitModel(settings).IsDefault);
    }

    [Fact]
    public async Task AlertsAreCompactRowsWithAllCapsHeadlinesInSentenceCaseBehindDetails()
    {
        var alert = WeatherFakes.Alert("storm", AlertSeverity.Severe, Now.AddHours(3), Now.AddHours(4)) with
        {
            Event = "Winter Storm Warning",
            Headline = "WINTER STORM WARNING ISSUED DECEMBER 22 BY NWS PORTLAND OR. HEAVY SNOW EXPECTED.",
        };
        var mixed = WeatherFakes.Alert("wind", AlertSeverity.Moderate, Now.AddHours(2)) with { Headline = "Wind Advisory for the COAST" };
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Alerts = WeatherFakes.Alerts(alert, mixed) };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        var rows = tab.FindAll("li.weather-alerts__alert");
        Assert.Equal(2, rows.Count);
        var summary = rows[0].QuerySelector(".weather-alerts__summary")!;
        Assert.Equal("Severe", summary.QuerySelector(".status-chip")?.TextContent.Trim());
        Assert.Equal("Winter Storm Warning", summary.QuerySelector("h4")!.TextContent);
        Assert.Equal("Until Tue 22 Dec 12:00", summary.QuerySelector(".weather-alerts__when")!.TextContent);
        Assert.DoesNotContain("WINTER", summary.TextContent);

        var details = rows[0].QuerySelector("details")!;
        Assert.Null(details.GetAttribute("open"));
        Assert.Equal("Winter storm warning issued december 22 by nws portland or. Heavy snow expected.",
            details.QuerySelector(".weather-alerts__headline")!.TextContent);
        Assert.NotNull(details.QuerySelector("a[href='https://www.weather.gov/pqr/']"));
        Assert.Equal("Wind Advisory for the COAST", rows[1].QuerySelector(".weather-alerts__headline")!.TextContent);
    }

    [Fact]
    public async Task NearbyPlacesAcrossTheDateLineShareOneExpandableClusterAtTheSameScaleAsOnePlace()
    {
        var west = Oregon with { Longitude = -179.8, Latitude = 10 };
        var east = Maine with { Longitude = 179.8, Latitude = 10.1 };
        var third = Leeds with { Longitude = 179.6, Latitude = 10.2 };
        await using var one = CreateContext(new());
        var single = one.Render<WeatherOverview>(parameters => parameters
            .Add(overview => overview.Context, new([], null, default, default, OwnerId: OwnerId))
            .Add(overview => overview.Model, new([new(west, "West", "West", "1 °C", false, null)], default)));
        await using var several = CreateContext(new(new(west, "West", false), new(east, "East", false), new(third, "Third", false)));
        var tab = Render(several);

        var cluster = Assert.Single(tab.FindAll(".weather-overview__pin"));
        Assert.InRange(MapPercent(cluster, "left"), 47, 53);
        Assert.InRange(MapPercent(cluster, "top"), 47, 53);
        Assert.Equal("3 places nearby: West, East, Third", cluster.GetAttribute("aria-label"));
        Assert.Equal("false", cluster.GetAttribute("aria-expanded"));
        Assert.Empty(tab.FindAll(".weather-overview__cluster"));
        var outlines = tab.FindAll(".weather-overview__outline");
        Assert.Equal(2, outlines.Count);
        Assert.Equal(MapPercent(single.Find(".weather-overview__outline"), "width"), MapPercent(outlines[0], "width"));

        await cluster.ClickAsync(new());
        Assert.Equal("true", tab.Find(".weather-overview__pin").GetAttribute("aria-expanded"));
        var places = tab.FindAll(".weather-overview__cluster-place");
        Assert.Equal(["West", "East", "Third"], places.Select(place => place.QuerySelector("strong")!.TextContent));
        await places[1].ClickAsync(new());
        Assert.Equal("East", SelectedTab(tab));
    }

    [Fact]
    public async Task OverviewFitsContinentsAndShowsUnavailableTemperaturesWithoutReadingTheProviders()
    {
        var cape = new WeatherLocation(5, "Cape Town", null, "South Africa", -33.92, 18.42);
        var inputs = new WeatherInputsFake(new(Oregon, null, false), new(Leeds, null, false), new(cape, null, false));
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        var pins = tab.FindAll(".weather-overview__pin");
        Assert.Equal(3, pins.Count);
        Assert.Equal(3, tab.FindAll(".weather-overview__place").Count);
        Assert.All(pins, pin =>
        {
            Assert.InRange(MapPercent(pin, "left"), 15, 85);
            Assert.InRange(MapPercent(pin, "top"), 15, 85);
            Assert.EndsWith("Forecast not loaded yet", pin.GetAttribute("aria-label"));
        });
        Assert.True(MapPercent(pins[0], "left") < MapPercent(pins[1], "left"));
        Assert.True(MapPercent(pins[1], "top") < MapPercent(pins[2], "top"));
        Assert.All(tab.FindAll(".weather-overview__place"), place => Assert.Contains("Forecast not loaded yet", place.TextContent));
        Assert.Empty(inputs.Reads);
    }

    [Fact]
    public async Task OverviewUpdatesFromTheSharedRefreshAndShowsOnlyTheHighestActiveSeverity()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", false), new SavedWeatherPlace(Leeds, null, false));
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        IElement Pin() => tab.FindAll(".weather-overview__pin").Single(pin => pin.GetAttribute("aria-label")!.StartsWith("Home", StringComparison.Ordinal));
        inputs.Latest[Oregon.Id] = PlaceReadings.None with
        {
            Weather = WeatherFakes.Report(Estimate with { Temperature = 0 }),
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("old", AlertSeverity.Extreme, Now.AddMinutes(-1)),
                WeatherFakes.Alert("current", AlertSeverity.Severe, Now.AddMinutes(1)),
                WeatherFakes.Alert("minor", AlertSeverity.Minor, Now.AddHours(1))),
        };

        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));

        Assert.EndsWith("0 °C, Severe alert", Pin().GetAttribute("aria-label"));
        Assert.Contains("Severe alert", tab.Find(".weather-overview__place").TextContent);
        Assert.Empty(inputs.Reads);

        clock.Advance(TimeSpan.FromMinutes(2));
        tab.WaitForAssertion(() => Assert.EndsWith("Minor alert", Pin().GetAttribute("aria-label")));
    }

    [Fact]
    public async Task MapAssetFailureLeavesTheAccessiblePlaceListUsable()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Leeds, "Family", false), new SavedWeatherPlace(Oregon, null, false));
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        await tab.Find(".weather-overview__outline").TriggerEventAsync("onerror", EventArgs.Empty);

        Assert.Empty(tab.FindAll(".weather-overview__map"));
        Assert.Contains("The map is unavailable", tab.Find("[role=status][data-state=weather-overview-map-unavailable]").TextContent);
        var place = tab.Find(".weather-overview__place");
        Assert.Contains("Family (Leeds, England, United Kingdom)", place.TextContent);
        await place.ClickAsync(new());
        Assert.Equal("Family", SelectedTab(tab));
    }

    [Fact]
    public async Task ALateReadForAnotherTabDoesNotReplaceTheSelectedPlacesWeather()
    {
        var late = new TaskCompletionSource<WeatherReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false))
        {
            ReadOverride = location => location.Id == Oregon.Id ? late.Task
                : Task.FromResult(WeatherFakes.Report(Estimate with { Temperature = 3 })),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        Assert.NotNull(tab.Find("[data-state=weather-loading]"));

        await SelectTab(tab, "Portland, Maine");
        // The late read resumes on the renderer after SetResult returns, so wait for its render before using the DOM.
        var renders = tab.RenderCount;
        await tab.InvokeAsync(() => late.SetResult(WeatherFakes.Report(Estimate with { Temperature = 15 })));
        tab.WaitForState(() => tab.RenderCount > renders);

        var detail = tab.Find("[aria-labelledby=weather-conditions-title]");
        Assert.Contains("Portland, Maine", detail.TextContent);
        Assert.Equal("3 °C", detail.QuerySelector("dd")?.TextContent);
        await SelectTab(tab, "Portland, Oregon");
        Assert.Equal("15 °C", tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);
    }

    [Fact]
    public async Task ReopensOnTheLastViewedPlaceAndRemembersTheNextChoice()
    {
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        context.JSInterop.Setup<string?>("localStorage.getItem", LastViewedKey).SetResult(Maine.Id.ToString());
        var saved = context.JSInterop.SetupVoid("localStorage.setItem", LastViewedKey, Oregon.Id.ToString()).SetVoidResult();
        var tab = Render(context);

        // Places that share a city name add the region to tell them apart.
        Assert.Equal(["Overview", "Portland, Oregon", "Portland, Maine"], TabNames(tab));
        Assert.Equal("Portland, Maine", SelectedTab(tab));
        // The default isn't read first only to be replaced by the restored place.
        Assert.Equal([Maine.Id], inputs.Reads);

        await SelectTab(tab, "Portland, Oregon");
        Assert.Single(saved.Invocations);
    }

    [Fact]
    public async Task TheLastViewedPlaceIsKeptUntilSavedPlacesFinishLoading()
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false)) { ListGate = () => listed.Task };
        await using var context = CreateContext(inputs);
        context.JSInterop.Setup<string?>("localStorage.getItem", LastViewedKey).SetResult(Maine.Id.ToString());
        var tab = Render(context);
        Assert.Empty(tab.FindAll(".weather-tabs__tab"));

        await tab.InvokeAsync(listed.SetResult);

        tab.WaitForAssertion(() => Assert.Equal("Portland, Maine", SelectedTab(tab)));
        Assert.Equal([Maine.Id], inputs.Reads);
    }

    [Fact]
    public async Task ALiveReadThatFinishesAfterARefreshDoesNotReplaceTheRefreshedReading()
    {
        var live = new TaskCompletionSource<WeatherReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { ReadOverride = _ => live.Task };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        Assert.NotNull(tab.Find("[data-state=weather-loading]"));

        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Weather = WeatherFakes.Report(Estimate with { Temperature = 21 }) };
        SetJobs(tab, Job("refresh", WorkItemStatus.Running, "Refreshed 1 of 2 places."));
        tab.WaitForAssertion(() => Assert.Equal("21 °C", tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent));
        await tab.InvokeAsync(() => live.SetResult(WeatherFakes.Report(Estimate with { Temperature = 4 })));

        Assert.Equal("21 °C", tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);
    }

    [Fact]
    public async Task ThePlaceStripKeepsTheCurrentTabInViewWhenTabsChangeWithoutANewSelection()
    {
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false), new(Leeds, null, false));
        await using var context = CreateContext(inputs);
        var strip = context.JSInterop.SetupModule("./_content/TayOs.Panes/weather/tabs.js");
        strip.SetupVoid("track", _ => true).SetVoidResult();
        var reveal = strip.SetupVoid("reveal", _ => true);
        reveal.SetVoidResult();
        var tab = Render(context);
        tab.WaitForAssertion(() => Assert.NotEmpty(reveal.Invocations));
        var count = reveal.Invocations.Count;

        await SelectTab(tab, "Leeds");
        tab.WaitForAssertion(() => Assert.Equal(count + 1, reveal.Invocations.Count));

        // Renaming a place can widen or reorder tabs without changing the selection or the number of places.
        await inputs.RenameAsync(Maine.Id, "A much longer name for the second Portland", default);
        await ReloadAsync(tab, context, WeatherPaneView.SavedPlacesChanged);
        tab.WaitForAssertion(() => Assert.Equal(count + 2, reveal.Invocations.Count));
    }

    [Fact]
    public async Task ALongPlaceNameIsTruncatedWithItsFullNameAvailable()
    {
        var label = new string('L', SavedWeatherPlace.MaxLabelLength);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, label, true), new SavedWeatherPlace(Maine, null, false));
        await using var context = CreateContext(inputs);
        var button = Render(context).Find(".weather-tabs__tab[aria-current=true]");

        Assert.Equal(label, button.QuerySelector(".weather-tabs__name")!.TextContent);
        Assert.Equal($"{label} (Portland, Oregon, United States)", button.GetAttribute("title"));
        Assert.StartsWith($"{label} (Portland, Oregon, United States)", button.GetAttribute("aria-label"));
    }

    [Fact]
    public async Task DefaultCanBeRenamedAndRemovedWithoutAutomaticallyChoosingAnother()
    {
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        var routed = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather", ItemId: Oregon.Id.ToString()));
        var tab = routed.Tab;

        await tab.Find("#weather-place-label").InputAsync("West coast");
        await tab.Find("[aria-labelledby=weather-manage-title] form").SubmitAsync();
        Assert.Contains("West coast", tab.Find("[aria-labelledby=weather-saved-title]").TextContent);

        Assert.Equal("Remove place: West coast", tab.Find(".action-confirmation button").GetAttribute("aria-label"));
        await Button(tab, "Remove place");
        await Button(tab, "Confirm removal");
        Assert.Equal(ConnectionRoutes.List, Assert.Single(routed.Navigations));
        Assert.Empty(tab.FindAll("a[aria-label='Manage West coast']"));
        Assert.False(Assert.Single(inputs.Places).IsDefault);

        routed.Go(new PaneDestination(ConnectionRoutes.PaneId, "weather", ItemId: Maine.Id.ToString()));
        await tab.Find("button[aria-label='Set Portland, Maine, United States as default']").ClickAsync(new());
        Assert.True(Assert.Single(inputs.Places).IsDefault);
        Assert.Contains("Default", tab.Find("[aria-labelledby=weather-saved-title]").TextContent);
        Assert.Empty(inputs.Reads);
    }

    [Fact]
    public async Task MakingAPlaceDefaultMovesItToTheFrontOfTheSettingsList()
    {
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, "Work", false));
        await using var context = CreateContext(inputs);
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        string[] ManageLinks() => tab.FindAll("[aria-labelledby=weather-saved-title] a")
            .Select(link => link.GetAttribute("aria-label")!).ToArray();

        Assert.Equal(["Manage Home", "Manage Work"], ManageLinks());
        await tab.Find("button[aria-label='Set Work as default']").ClickAsync(new());
        Assert.Equal(["Manage Work", "Manage Home"], ManageLinks());
        Assert.Equal(Maine.Id, Assert.Single(inputs.Places, place => place.IsDefault).Location.Id);
    }

    [Fact]
    public async Task SelectingAPlacePutsAlertsBeforeItsWeatherReadingsAndLeavesSettingsOut()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false))
        {
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("a", AlertSeverity.Severe, Now.AddHours(1))),
        };
        await using var context = CreateContext(inputs);
        context.StubPaneShell("weather-places");
        context.ComponentFactories.AddStub<WeatherPlaceTabs>();
        var tab = Render(context);

        // Act
        await tab.InvokeAsync(() => tab.ControlModel<WeatherPlaceTabs, WeatherTabsControl>().Select.InvokeAsync(Maine.Id));

        // Assert
        Assert.Equal(Maine.Id, tab.ControlModel<WeatherPlaceTabs, WeatherTabsControl>().Selected);
        Assert.Equal("weather-places", Assert.Single(tab.PaneControls(), control => control.Region == PaneRegion.Top).Id);
        Assert.Equal(["weather-alerts", "weather-conditions", "weather-forecast", "weather-radar", "weather-credits"],
            tab.PaneControls().Where(control => control.Region == PaneRegion.Main).Select(control => control.Id));
        Assert.DoesNotContain(tab.PaneControls(), control => control.Region is PaneRegion.Side or PaneRegion.Primary);
    }

    [Fact]
    public async Task RefreshQueuesOneJobForAllSavedPlacesAndShowsThatItIsQueued()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var queued = new List<TabWorkRequest>();
        orchestrator.QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var request = call.Arg<TabWorkRequest>();
            queued.Add(request);
            return Job(request.Id, WorkItemStatus.Queued);
        });
        await using var context = CreateContext(inputs, orchestrator: orchestrator);
        context.StubPaneShell();
        var tab = Render(context);
        var refresh = Assert.Single(tab.PaneControls().OfType<PaneButtonControl>(), control => control.Button.Kind == PaneActionKind.Refresh);

        // Act
        await tab.InvokeAsync(() => refresh.Button.Click.InvokeAsync());

        // Assert
        var request = Assert.Single(queued);
        Assert.Equal(WeatherPaneView.RefreshKind, request.Kind);
        Assert.Null(request.ConnectionAlias);
        Assert.Equal(PaneRegion.CommandActions, refresh.Region);
        Assert.Equal("Refresh weather, alerts and radar for all saved places", refresh.Button.AccessibleLabel);
        Assert.True(tab.PaneControls().OfType<PaneButtonControl>().Single(control => control.Id == refresh.Id).Button.Busy);
        Assert.Contains("Refresh queued", Assert.Single(tab.PaneControls().OfType<PaneTextControl>(),
            control => control.Id == "weather-refresh-progress").Text);
    }

    [Theory]
    [InlineData(WorkItemStatus.Running, true, "Refreshed 1 of 2 places.")]
    [InlineData(WorkItemStatus.Completed, false, "Refreshed weather for 2 places.")]
    [InlineData(WorkItemStatus.Failed, false, "Weather providers are temporarily unavailable.")]
    public async Task TheRefreshControlsReflectTheLatestJobOutcome(WorkItemStatus status, bool busy, string message)
    {
        // Arrange
        await using var context = CreateContext(new(new(Oregon, null, true), new(Maine, null, false)));
        context.StubPaneShell();
        var tab = Render(context);
        SetJobs(tab, Job("refresh", WorkItemStatus.Running));

        // Act
        SetJobs(tab, Job("refresh", status, message) with { UpdatedAt = Now.AddMinutes(1) });

        // Assert
        var controls = tab.PaneControls();
        Assert.Equal(busy, controls.OfType<PaneButtonControl>().Single(control => control.Id == "weather-refresh").Button.Busy);
        if (busy)
            Assert.Contains(message, Assert.Single(controls.OfType<PaneTextControl>(), control => control.Id == "weather-refresh-progress").Text);
        else
            Assert.DoesNotContain(controls, control => control.Id == "weather-refresh-progress");
        if (status == WorkItemStatus.Failed)
            Assert.Contains(message, Assert.Single(controls.OfType<PaneStateControl>(), control => control.Id == "weather-refresh-failed").Text);
    }

    [Fact]
    public async Task ARefreshProgressUpdateShowsNewReadingsAndAlertsWithoutAnotherProviderRead()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        context.StubPaneShell("weather-conditions", "weather-places");
        context.ComponentFactories.AddStub<WeatherConditions>();
        context.ComponentFactories.AddStub<WeatherPlaceTabs>();
        var tab = Render(context);
        inputs.Latest[Oregon.Id] = new(WeatherFakes.Report(Estimate with { Temperature = 21 }), false,
            WeatherFakes.Alerts(), false, WeatherFakes.Radar(), false);
        inputs.Latest[Maine.Id] = new(WeatherFakes.Report(Estimate with { Temperature = 7 }), false,
            WeatherFakes.Alerts(WeatherFakes.Alert("m", AlertSeverity.Minor, Now.AddHours(2))), false, WeatherFakes.Radar(), false);

        // Act
        SetJobs(tab, Job("refresh", WorkItemStatus.Running, "Refreshed 1 of 2 places."));

        // Assert
        Assert.Equal(21, tab.ControlModel<WeatherConditions, WeatherConditionsControl>().Current?.Temperature);
        var maine = Assert.Single(tab.ControlModel<WeatherPlaceTabs, WeatherTabsControl>().Places, place => place.Id == Maine.Id);
        Assert.Equal((1, AlertSeverity.Minor), (maine.ActiveAlerts, maine.AlertSeverity));
        Assert.Equal([Oregon.Id], inputs.Reads);
    }

    [Fact]
    public async Task AgesEstimatesInPlaceAndDistinguishesRealZeroMissingAndUnavailable()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        var conditions = () => tab.Find("[aria-labelledby=weather-conditions-title]");

        Assert.Contains("As of 07:15", conditions().TextContent);
        Assert.DoesNotContain("Model estimates", conditions().TextContent);
        Assert.Equal(Estimate.ModelTime.ToString("O"), conditions().QuerySelector("time")?.GetAttribute("datetime"));
        Assert.Equal(["10 °C", "Unavailable", "12 °C", "4 °C", "8 km/h", "91 %", "0 mm"],
            conditions().QuerySelectorAll("dd").Select(reading => reading.TextContent));
        Assert.DoesNotContain("Stale", conditions().TextContent);

        clock.Advance(TimeSpan.FromMinutes(15));
        tab.WaitForAssertion(() => Assert.Contains("Stale", conditions().TextContent));
        Assert.Single(inputs.Reads);

        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Weather = inputs.Report with { Current = null } };
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));
        Assert.NotNull(tab.Find("[data-state=weather-unavailable]"));
        Assert.DoesNotContain("Stale", conditions().TextContent);
        Assert.Empty(conditions().QuerySelectorAll("time, dd"));
    }

    [Fact]
    public async Task ConditionsTakeTodaysHighAndLowFromThePlacesCurrentDay()
    {
        var forecast = WeatherFakes.Forecast;
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Report = WeatherFakes.Report(forecast: forecast with { Days = [forecast.Days[1]] }),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        var labels = tab.FindAll("[aria-labelledby=weather-conditions-title] dt").Select(dt => dt.TextContent.Trim()).ToArray();
        Assert.Equal(["Temperature", "Feels like", "Wind", "Humidity", "Precipitation"], labels);
    }

    [Fact]
    public async Task ForecastShowsPlaceTimesAndMissingValues()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        var forecast = Render(context).Find("[aria-labelledby=weather-forecast-title]");

        Assert.Equal("Times in Pacific Standard Time (UTC−8).", forecast.QuerySelector(".weather-forecast__zone")?.TextContent);
        Assert.DoesNotContain("Retrieved", forecast.TextContent);
        Assert.Null(forecast.QuerySelector(".weather-forecast__source time"));
        Assert.Equal([
                ["Tue 22 Dec", "08:00", "Condition unavailable", "Temperature 10 °C", "Precipitation chance 40 %", "Wind 8 km/h", "Gusts 20 km/h"],
                ["Tue 22 Dec", "09:00", "Condition unavailable", "Temperature Unavailable", "Precipitation chance 45 %", "Wind 9 km/h", "Gusts Unavailable"],
            ], WeatherFakes.GraphHours(forecast));
        Assert.Equal("time", forecast.QuerySelector(".weather-graph__hour")!.GetAttribute("aria-current"));
        Assert.Equal([
                ["Today, Tue 22 Dec", "Condition unavailable", "Precipitation chance 60 %", "Low 4 °C", "High 12 °C"],
                ["Wed 23 Dec", "Condition unavailable", "Precipitation chance Unavailable", "Low Unavailable", "High 9 °C"],
            ], WeatherDailyOutlookTests.DayRows(forecast));
    }

    [Theory]
    [InlineData("America/Los_Angeles", null)]
    [InlineData("America/Tijuana", null)]
    [InlineData("Europe/London", "Times in Pacific Standard Time (UTC−8).")]
    public async Task ForecastNamesThePlacesZoneOnlyWhenTheDeviceHasAnotherOffset(string device, string? label)
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        context.JSInterop.SetupModule("./_content/TayOs.Panes/weather/device.js").Setup<string?>("getTimeZone").SetResult(device);
        var tab = Render(context);

        tab.WaitForAssertion(() => Assert.Equal(label,
            tab.Find("[aria-labelledby=weather-forecast-title]").QuerySelector(".weather-forecast__zone")?.TextContent));
        Assert.DoesNotContain("Retrieved", tab.Find("[aria-labelledby=weather-forecast-title]").TextContent);
    }

    [Fact]
    public async Task ReaderCreditsOnlyItsReadingSources()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("warn", AlertSeverity.Severe, Now.AddHours(1))),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        var credits = Assert.Single(tab.FindAll("[aria-labelledby=weather-credits-title]"));
        (string Text, string? Url)[] expected =
        [
            ("Weather data by Open-Meteo.com", WeatherFakes.OpenMeteo.SourceUrl),
            ("CC BY 4.0", WeatherFakes.OpenMeteo.LicenceUrl),
            ("Alerts from the National Weather Service", "https://www.weather.gov/documentation/services-web-api"),
            ("Radar and base map from NOAA/NWS", "https://www.weather.gov/gis/cloudgiswebservices"),
        ];
        Assert.Equal(expected, credits.QuerySelectorAll("a").Select(link => (link.TextContent, link.GetAttribute("href"))));
        foreach (var (_, url) in expected)
            Assert.Single(tab.FindAll($"a[href='{url}']"));
        Assert.Empty(tab.FindAll("a[href='https://www.geonames.org/']"));
    }

    [Fact]
    public async Task APlaceOutsideTheUsShowsOnlyItsOwnForecastProviderAndLicence()
    {
        var credit = new WeatherCredit("Example Weather", "https://weather.example.com/", "CC0", "https://example.com/licence");
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Leeds, null, true))
        {
            Report = WeatherFakes.Report() with { Credit = credit },
            Alerts = new(Now, AlertCoverage.NotCovered, []),
            Radar = new(Now, RadarCoverage.NotCovered, [], null),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        var credits = Assert.Single(tab.FindAll("[aria-labelledby=weather-credits-title]"));
        Assert.Equal(["Weather data by Example Weather", "CC0"], credits.QuerySelectorAll("a").Select(link => link.TextContent));
        Assert.Equal([credit.SourceUrl, credit.LicenceUrl], credits.QuerySelectorAll("a").Select(link => link.GetAttribute("href")));
    }

    [Fact]
    public async Task ForecastKeepsRepeatedFallBackHoursInOrderAndDistinct()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var firstOne = new DateTimeOffset(2026, 11, 1, 5, 0, 0, TimeSpan.Zero);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Maine, null, true))
        {
            Report = WeatherFakes.Report(forecast: new(eastern,
                [new(firstOne, 6, null, null, null), new(firstOne.AddHours(1), 5, null, null, null), new(firstOne.AddHours(2), 4, null, null, null)], [])),
        };
        await using var context = CreateContext(inputs);
        var forecast = Render(context).Find("[aria-labelledby=weather-forecast-title]");

        Assert.Equal(["01:00 (UTC-04:00)", "01:00 (UTC-05:00)", "02:00"], WeatherFakes.GraphHours(forecast).Select(cell => cell[1]));
        Assert.Contains("unavailable", forecast.QuerySelector("[data-state=weather-daily-unavailable]")!.TextContent);
    }

    [Fact]
    public async Task PreferenceChangedInSettingsUpdatesReaderConditionsAndForecast()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Unit = TemperatureUnit.Fahrenheit };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        string[] Readings() => tab.FindAll("[aria-labelledby=weather-conditions-title] dd").Select(dd => dd.TextContent).ToArray();

        Assert.Equal(["50 °F", "Unavailable", "54 °F", "39 °F", "5 mph", "91 %", "0 in"], Readings());
        Assert.Equal(["Tue 22 Dec", "08:00", "Condition unavailable", "Temperature 50 °F", "Precipitation chance 40 %", "Wind 5 mph", "Gusts 12 mph"],
            WeatherFakes.GraphHours(tab.Find("[aria-labelledby=weather-forecast-title]"))[0]);
        Assert.Empty(tab.FindAll("input[value=Fahrenheit]"));

        var settings = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        Assert.True(settings.Find("input[value=Fahrenheit]").HasAttribute("checked"));
        await settings.Find("input[value=Celsius]").ClickAsync(new());
        await ReloadAsync(tab, context, WeatherPaneView.PreferencesChanged);

        Assert.Equal([TemperatureUnit.Celsius], inputs.UnitWrites);
        Assert.Equal("10 °C", Readings()[0]);
        Assert.Equal("Temperature 10 °C", WeatherFakes.GraphHours(tab.Find("[aria-labelledby=weather-forecast-title]"))[0][3]);
        Assert.Single(inputs.Reads);
    }

    [Fact]
    public async Task MissingForecastIsDistinctFromCurrentConditions()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Report = new(Now, Estimate, null) };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.Contains("forecast is unavailable", tab.Find("[data-state=weather-forecast-unavailable]").TextContent);
        Assert.Empty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
    }

    [Fact]
    public async Task ForecastStillMarksAStaleReading()
    {
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)), clock);
        var tab = Render(context);
        var forecast = () => tab.Find("[aria-labelledby=weather-forecast-title]");
        Assert.DoesNotContain("Stale", forecast().TextContent);

        clock.Advance(TimeSpan.FromHours(1));
        tab.WaitForAssertion(() => Assert.Contains("Stale", forecast().QuerySelector(".weather-forecast__source")!.TextContent));
        Assert.DoesNotContain("Retrieved", forecast().TextContent);
    }

    [Fact]
    public async Task RadarShowsTheLatestFrameWithoutTimeTextAndTheMapPausesAndResumesIt()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        var radar = () => tab.Find("[aria-labelledby=weather-radar-title]");

        Assert.Equal("/weather/radar/images/frame2", ShownFrame(tab));
        Assert.Equal("/weather/radar/images/base", radar().QuerySelector("img:not(.weather-radar__frame)")?.GetAttribute("src"));
        Assert.DoesNotContain("Latest", radar().TextContent);
        Assert.DoesNotContain("07:", radar().TextContent);
        Assert.Empty(radar().QuerySelectorAll("time, .weather-radar__frames, .weather-radar__time, .weather-radar__source"));
        Assert.Equal(["weather-radar__map weather-radar__toggle"], radar().QuerySelectorAll("button").Select(button => button.ClassName));
        Assert.Contains("Precipitation intensity", radar().QuerySelector("figure")!.TextContent);
        Assert.Empty(radar().QuerySelectorAll("[data-state]"));

        tab.WaitForAssertion(() => Assert.Equal("Pause precipitation radar around Portland, Oregon, United States", Toggle(tab).GetAttribute("aria-label")));
        Assert.Equal("button", Toggle(tab).GetAttribute("type"));
        clock.Advance(RadarLatestHold);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame0", ShownFrame(tab)));

        await Toggle(tab).ClickAsync(new());
        Assert.Equal("Play precipitation radar around Portland, Oregon, United States", Toggle(tab).GetAttribute("aria-label"));
        clock.Advance(RadarLatestHold * 3);
        Assert.Equal("/weather/radar/images/frame0", ShownFrame(tab));

        await Toggle(tab).ClickAsync(new());
        Assert.Equal("Pause precipitation radar around Portland, Oregon, United States", Toggle(tab).GetAttribute("aria-label"));
        clock.Advance(RadarFrameInterval);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame1", ShownFrame(tab)));
        Assert.NotNull(radar().QuerySelector("[data-state=weather-radar-no-precipitation]"));
        Assert.Equal("Pause precipitation radar around Portland, Oregon, United States, no precipitation detected", Toggle(tab).GetAttribute("aria-label"));
        Assert.DoesNotContain("Delayed", radar().TextContent);

        clock.Advance(TimeSpan.FromMinutes(20));
        tab.WaitForAssertion(() => Assert.Contains("Delayed", radar().TextContent));
        Assert.Single(inputs.RadarReads);
    }

    [Fact]
    public async Task RadarLoopsByItselfAndHoldsTheLatestFrameLonger()
    {
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)), clock);
        var tab = Render(context);

        tab.WaitForAssertion(() => Assert.StartsWith("Pause", Toggle(tab).GetAttribute("aria-label")));
        Assert.Equal("true", Toggle(tab).GetAttribute("data-playing"));
        Assert.Equal("/weather/radar/images/frame2", ShownFrame(tab));

        clock.Advance(RadarFrameInterval);
        Assert.Equal("/weather/radar/images/frame2", ShownFrame(tab));
        clock.Advance(RadarLatestHold - RadarFrameInterval);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame0", ShownFrame(tab)));
        clock.Advance(RadarFrameInterval);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame1", ShownFrame(tab)));
        clock.Advance(RadarFrameInterval);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame2", ShownFrame(tab)));
        clock.Advance(RadarLatestHold);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame0", ShownFrame(tab)));
    }

    [Fact]
    public async Task RenamingThePlaceKeepsRadarPaused()
    {
        var clock = new FakeTimeProvider(Now);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", true));
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        tab.WaitForAssertion(() => Assert.StartsWith("Pause", Toggle(tab).GetAttribute("aria-label")));
        await Toggle(tab).ClickAsync(new());

        await inputs.RenameAsync(Oregon.Id, "West coast", default);
        await ReloadAsync(tab, context, WeatherPaneView.SavedPlacesChanged);
        Assert.Contains("West coast", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.Equal("Play precipitation radar around West coast", Toggle(tab).GetAttribute("aria-label"));
        clock.Advance(RadarLatestHold * 3);
        Assert.Equal("/weather/radar/images/frame2", ShownFrame(tab));
    }

    [Fact]
    public async Task RadarStartsPausedOnTheLatestFrameWhenTheUserPrefersReducedMotion()
    {
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)), clock);
        var module = context.JSInterop.SetupModule("./_content/TayOs.Panes/weather/radar.js");
        module.Mode = JSRuntimeMode.Loose;
        module.Setup<bool>("prefersReducedMotion").SetResult(true);
        var tab = Render(context);

        tab.WaitForAssertion(() => Assert.Single(module.Invocations["observe"]));
        Assert.StartsWith("Play", Toggle(tab).GetAttribute("aria-label"));
        Assert.Equal("false", Toggle(tab).GetAttribute("data-playing"));
        clock.Advance(RadarLatestHold * 3);
        Assert.Equal("/weather/radar/images/frame2", ShownFrame(tab));

        await Toggle(tab).ClickAsync(new());
        clock.Advance(RadarLatestHold);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame0", ShownFrame(tab)));
    }

    [Fact]
    public async Task RadarStopsWhileOffScreenOrInAHiddenTabAndResumesWhenShown()
    {
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)), clock);
        var tab = Render(context);
        tab.WaitForAssertion(() => Assert.StartsWith("Pause", Toggle(tab).GetAttribute("aria-label")));
        var view = tab.FindComponent<WeatherRadarView>().Instance;

        await view.SetVisible(false);
        clock.Advance(RadarLatestHold * 3);
        Assert.Equal("/weather/radar/images/frame2", ShownFrame(tab));

        await view.SetVisible(true);
        clock.Advance(RadarLatestHold);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame0", ShownFrame(tab)));
    }

    [Fact]
    public async Task ASingleRadarFrameIsAnImageWithoutPlayback()
    {
        var clock = new FakeTimeProvider(Now);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Radar = WeatherFakes.Radar(RadarFrameState.Precipitation) };
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        var radar = tab.Find("[aria-labelledby=weather-radar-title]");

        Assert.Empty(radar.QuerySelectorAll("button, time"));
        var map = radar.QuerySelector(".weather-radar__map")!;
        Assert.Equal(("img", "Precipitation radar around Portland, Oregon, United States"), (map.GetAttribute("role"), map.GetAttribute("aria-label")));
        clock.Advance(RadarLatestHold * 3);
        Assert.Equal("/weather/radar/images/frame0", ShownFrame(tab));
    }

    private static string? ShownFrame(IRenderedComponent<WeatherTab> tab) =>
        tab.Find("[aria-labelledby=weather-radar-title]").QuerySelector(".weather-radar__frame:not([hidden])")?.GetAttribute("src");

    private static IElement Toggle(IRenderedComponent<WeatherTab> tab) => tab.Find("button.weather-radar__toggle");

    [Fact]
    public async Task RadarImageErrorsShowUnavailableStatesAndARefreshRetriesTheSameUrls()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        await tab.Find(".weather-radar__frame:not([hidden])").TriggerEventAsync("onerror", EventArgs.Empty);
        Assert.Empty(tab.FindAll(".weather-radar__frame:not([hidden])"));
        Assert.NotNull(tab.Find("[data-state=weather-radar-frame-unavailable]"));
        Assert.EndsWith(", frame unavailable", tab.Find("button.weather-radar__toggle").GetAttribute("aria-label"));
        await tab.Find("img.weather-radar__layer:not(.weather-radar__frame)").TriggerEventAsync("onerror", EventArgs.Empty);
        Assert.NotNull(tab.Find("[data-state=weather-radar-no-base-map]"));


        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Radar = WeatherFakes.Radar() };
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));
        Assert.Equal("/weather/radar/images/frame2", tab.Find(".weather-radar__frame:not([hidden])").GetAttribute("src"));
        Assert.Equal("/weather/radar/images/base", tab.Find("img.weather-radar__layer:not(.weather-radar__frame)").GetAttribute("src"));
        Assert.Empty(tab.FindAll("[data-state=weather-radar-frame-unavailable], [data-state=weather-radar-no-base-map]"));
    }

    [Fact]
    public async Task SlowRadarDoesNotBlockWeather()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        var late = new TaskCompletionSource<RadarReport>();
        inputs.RadarOverride = (_, _) => late.Task;
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
        Assert.NotNull(tab.Find("[data-state=weather-radar-loading]"));

        await tab.InvokeAsync(() => late.SetResult(WeatherFakes.Radar(RadarFrameState.Precipitation)));
        Assert.Single(tab.FindAll(".weather-radar__frame"));
    }

    [Fact]
    public async Task APlaceWithRadarButNoAlertCoverageSaysOnlyAlertsAreUnavailable()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Leeds, null, true));
        inputs.Latest[Leeds.Id] = PlaceReadings.None with
        {
            Alerts = AlertReport.NotCovered(Now), Radar = WeatherFakes.Radar(RadarFrameState.Precipitation),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Equal("Official alerts aren't available for this place.", tab.Find("[data-state=weather-alerts-no-coverage]").TextContent.Trim());
        Assert.Empty(tab.FindAll("[data-state=weather-no-coverage], [data-state=weather-radar-no-coverage]"));
        Assert.NotEmpty(tab.FindAll(".weather-radar__frame"));
    }

    [Fact]
    public async Task APlaceOutsideTheUsHasForecastButNoAlertOrRadarCoverage()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Leeds, null, true));
        inputs.Latest[Leeds.Id] = PlaceReadings.None with { Alerts = AlertReport.NotCovered(Now), Radar = RadarReport.NotCovered(Now) };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Equal("Official alerts and radar aren't available for this place.", tab.Find("[data-state=weather-no-coverage]").TextContent.Trim());
        Assert.Empty(tab.FindAll("[data-state=weather-radar-no-coverage], [data-state=weather-alerts-no-coverage]"));
        Assert.Empty(tab.FindAll("[aria-labelledby=weather-radar-title], [aria-labelledby=weather-alerts-title], .weather-alerts-none"));
        Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
        Assert.Empty(inputs.AlertReads);
        Assert.Empty(inputs.RadarReads);
    }

    [Fact]
    public async Task RadarFailuresKeepTheLastFrames()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            RadarOverride = (_, _) => Task.FromException<RadarReport>(new RadarUnavailableException()),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        Assert.Contains("temporarily unavailable", tab.Find("[data-state=weather-radar-unavailable]").TextContent);
        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);

        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Radar = WeatherFakes.Radar(RadarFrameState.Precipitation, RadarFrameState.Unavailable) };
        SetJobs(tab, Job("first", WorkItemStatus.Completed));
        var radar = tab.Find("[aria-labelledby=weather-radar-title]");
        Assert.NotNull(radar.QuerySelector("[data-state=weather-radar-frame-unavailable]"));

        inputs.Latest[Oregon.Id] = inputs.Latest[Oregon.Id] with { RadarFailed = true };
        SetJobs(tab, Job("second", WorkItemStatus.Completed));
        Assert.NotNull(tab.Find("[data-state=weather-radar-refresh-failed]"));
        Assert.NotNull(tab.Find("button.weather-radar__toggle"));
        Assert.NotNull(tab.Find("[data-state=weather-radar-frame-unavailable]"));
    }

    [Fact]
    public async Task ActiveAlertsShowTheMostSevereFirstWithReadableTimesAndDetails()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true), new SavedWeatherPlace(Leeds, null, false))
        {
            Alerts = WeatherFakes.Alerts(
                WeatherFakes.Alert("minor", AlertSeverity.Minor, Now.AddHours(4)),
                WeatherFakes.Alert("extreme", AlertSeverity.Extreme, Now.AddHours(3)),
                WeatherFakes.Alert("moderate", AlertSeverity.Moderate, Now.AddMinutes(5), Now.AddMinutes(30)),
                WeatherFakes.Alert("severe", AlertSeverity.Severe, Now.AddHours(6)) with { Effective = Now.AddHours(2) },
                WeatherFakes.Alert("open-ended", AlertSeverity.Unknown, null)),
        };
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);

        // Act
        var tab = Render(context);

        // Assert
        var alerts = tab.Find("[aria-labelledby=weather-alerts-title]");
        Assert.Contains("5 active alerts for Portland, Oregon", alerts.QuerySelector("h3")!.TextContent);
        var items = alerts.QuerySelectorAll("li.weather-alerts__alert");
        Assert.Equal(["Extreme", "Severe", "Moderate", "Minor", "Unknown"], items.Select(item => item.GetAttribute("data-severity")));
        Assert.Contains("Extreme Test Warning", items[0].QuerySelector("h4")!.TextContent);
        Assert.Equal("Until Tue 22 Dec 11:00", items[0].QuerySelector(".weather-alerts__when")!.TextContent);
        Assert.Equal("From Tue 22 Dec 10:00 until Tue 22 Dec 14:00", items[1].QuerySelector(".weather-alerts__when")!.TextContent);
        Assert.Equal("Until Tue 22 Dec 08:30", items[2].QuerySelector(".weather-alerts__when")!.TextContent);
        Assert.Equal("Until further notice", items[4].QuerySelector(".weather-alerts__when")!.TextContent);
        Assert.Contains("Severity unknown", items[4].TextContent);
        var details = items[0].QuerySelector("details")!;
        Assert.Contains("extreme headline", details.QuerySelector(".weather-alerts__headline")!.TextContent);
        Assert.Null(details.GetAttribute("open"));
        Assert.Contains("Multnomah County", details.TextContent);
        Assert.Contains("Avoid travel.", details.TextContent);
        Assert.Equal("NWS Portland OR", details.QuerySelector("a[href='https://www.weather.gov/pqr/']")?.TextContent);
        var selectedTab = tab.Find(".weather-tabs__tab[aria-current=true]");
        Assert.Equal("Portland, Oregon, United States, default place, 5 active alerts", selectedTab.GetAttribute("aria-label"));
        Assert.Equal("Extreme", selectedTab.GetAttribute("data-alert-severity"));
    }

    [Fact]
    public async Task AnExpiringAlertDisappearsWithoutAnotherProviderRead()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Alerts = WeatherFakes.Alerts(
                WeatherFakes.Alert("expires", AlertSeverity.Moderate, Now.AddMinutes(5)),
                WeatherFakes.Alert("remains", AlertSeverity.Minor, Now.AddHours(3))),
        };
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        tab.WaitForState(() => tab.FindAll("li.weather-alerts__alert").Count == 2);

        // Act
        clock.Advance(TimeSpan.FromMinutes(5));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("Minor", Assert.Single(tab.FindAll("li.weather-alerts__alert")).GetAttribute("data-severity")));
        Assert.Single(inputs.AlertReads);
    }

    [Fact]
    public async Task OneMinorAlertIsStillShownAsAnAlert()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("minor", AlertSeverity.Minor, Now.AddHours(1))),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Contains("Active alert for Portland, Oregon", tab.Find("#weather-alerts-title").TextContent);
        Assert.Equal("Minor", tab.Find("li.weather-alerts__alert").GetAttribute("data-severity"));
    }

    [Fact]
    public async Task AlertsDistinguishNoneNoCoverageAndFailuresWithoutBlockingWeather()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using (var context = CreateContext(inputs))
        {
            var tab = Render(context);
            Assert.Contains("No active alerts for Portland, Oregon", tab.Find(".weather-alerts-none").TextContent);
            Assert.Empty(tab.FindAll(".weather-tabs__alert"));
        }

        var pending = new TaskCompletionSource<AlertReport>();
        inputs.AlertsOverride = (_, _) => pending.Task;
        await using (var context = CreateContext(inputs))
        {
            var tab = Render(context);
            Assert.NotNull(tab.Find("[data-state=weather-alerts-loading]"));
            Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
            Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
            Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-radar-title]"));

            await tab.InvokeAsync(() => pending.SetException(new AlertsUnavailableException()));
            Assert.Contains("temporarily unavailable", tab.Find("[data-state=weather-alerts-unavailable]").TextContent);
            Assert.Empty(tab.FindAll(".weather-alerts-none"));

            // A later refresh brings alerts, then a failed refresh keeps the ones still active.
            inputs.Latest[Oregon.Id] = PlaceReadings.None with
            {
                Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("a", AlertSeverity.Severe, Now.AddHours(1))),
            };
            SetJobs(tab, Job("first", WorkItemStatus.Completed));
            Assert.Single(tab.FindAll("li.weather-alerts__alert"));

            inputs.Latest[Oregon.Id] = inputs.Latest[Oregon.Id] with { AlertsFailed = true };
            SetJobs(tab, Job("second", WorkItemStatus.Completed));
            Assert.NotNull(tab.Find("[data-state=weather-alerts-refresh-failed]"));
            Assert.Single(tab.FindAll("li.weather-alerts__alert"));
        }

        // A failed refresh with nothing still active must not read as an all-clear.
        inputs.AlertsOverride = null;
        inputs.Latest.Clear();
        await using (var context = CreateContext(inputs))
        {
            var tab = Render(context);
            Assert.NotNull(tab.Find(".weather-alerts-none"));

            inputs.Latest[Oregon.Id] = PlaceReadings.None with { Alerts = WeatherFakes.Alerts(), AlertsFailed = true };
            SetJobs(tab, Job("refresh", WorkItemStatus.Completed));
            Assert.Contains("temporarily unavailable", tab.Find("[data-state=weather-alerts-unavailable]").TextContent);
            Assert.Empty(tab.FindAll(".weather-alerts-none, [aria-labelledby=weather-alerts-title]"));
        }
    }

    [Fact]
    public async Task AnUnconfiguredWeatherCompanionIsShownOnceAsAChoiceNotAFailure()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            AlertsOverride = (_, _) => Task.FromException<AlertReport>(new ProviderDisabledException("NOAA / National Weather Service")),
            RadarOverride = (_, _) => Task.FromException<RadarReport>(new ProviderDisabledException("NOAA / National Weather Service")),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        var notice = tab.Find("[data-state=weather-alerts-disabled]");
        Assert.Contains("Add NOAA / National Weather Service in Weather places to get weather alerts and radar.",
            notice.TextContent);
        Assert.Equal("./connections/weather", notice.QuerySelector("a")!.GetAttribute("href"));
        Assert.DoesNotContain("temporarily unavailable", tab.Markup);
        Assert.DoesNotContain("Try Refresh", tab.Markup);
        Assert.Empty(tab.FindAll("[data-state=weather-radar-disabled], [data-state=weather-refresh-failed]"));
        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);

        // A completed refresh doesn't ask the provider again while it's still off.
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));
        Assert.Equal([Oregon.Id], inputs.AlertReads);

        // Turning the provider back on reads alerts and radar again.
        inputs.AlertsOverride = null;
        inputs.RadarOverride = null;
        await ReloadAsync(tab, context, IUserProviders.Changed);
        tab.WaitForAssertion(() => Assert.NotNull(tab.Find(".weather-alerts-none")));
        Assert.Empty(tab.FindAll("[data-state=weather-alerts-disabled]"));
        Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-radar-title]"));

        // Turning it off again rechecks even though alerts are cached, and a refresh's disabled reading replaces them.
        inputs.AlertsOverride = (_, _) => Task.FromException<AlertReport>(new ProviderDisabledException("NOAA / National Weather Service"));
        await ReloadAsync(tab, context, IUserProviders.Changed);
        tab.WaitForAssertion(() => Assert.NotNull(tab.Find("[data-state=weather-alerts-disabled]")));
        Assert.Empty(tab.FindAll(".weather-alerts-none"));
    }

    [Fact]
    public async Task ARefreshThatFindsAlertsTurnedOffReplacesCachedAlerts()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("a", AlertSeverity.Severe, Now.AddHours(1))),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        Assert.Single(tab.FindAll("li.weather-alerts__alert"));

        inputs.Latest[Oregon.Id] = PlaceReadings.None with { AlertsDisabled = "NOAA / National Weather Service" };
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));

        Assert.NotNull(tab.Find("[data-state=weather-alerts-disabled]"));
        Assert.Empty(tab.FindAll("li.weather-alerts__alert, [data-state=weather-alerts-unavailable]"));
    }

    [Fact]
    public async Task PlaceLinksRestoreTheLinkedPlaceThroughHistoryAndSurviveRenaming()
    {
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false), new(Leeds, null, false));
        await using var context = CreateContext(inputs);
        context.JSInterop.Setup<string?>("localStorage.getItem", LastViewedKey).SetResult(Leeds.Id.ToString());
        var shell = new RoutedWeather(context, WeatherPaneView.Place(Maine.Id));

        // The link wins over both the remembered and the default place, which aren't read.
        Assert.Equal("Portland", SelectedTab(shell.Tab));
        Assert.Equal([Maine.Id], inputs.Reads);

        await SelectTab(shell.Tab, "Leeds");
        Assert.Equal(WeatherPaneView.Place(Leeds.Id), shell.Navigations[^1]);
        Assert.Equal("./weather/places/3", new PaneRoutes([new WeatherPaneView()]).Href(shell.Navigations[^1]));
        shell.Go(shell.Navigations[^1]);
        Assert.Equal("Leeds", SelectedTab(shell.Tab));

        shell.Go(WeatherPaneView.Place(Maine.Id));
        Assert.Equal("Portland", SelectedTab(shell.Tab));
        shell.Go(new(WeatherPaneView.PaneId));
        Assert.Equal("Home", SelectedTab(shell.Tab));
        shell.Go(WeatherPaneView.Place(Leeds.Id));
        Assert.Equal("Leeds", SelectedTab(shell.Tab));

        // Renaming keeps the ID, so the same link still opens the place.
        await inputs.RenameAsync(Leeds.Id, "Work", default);
        await ReloadAsync(shell.Tab, context, WeatherPaneView.SavedPlacesChanged);
        shell.Go(new(WeatherPaneView.PaneId));
        shell.Go(WeatherPaneView.Place(Leeds.Id));
        Assert.Equal("Work", SelectedTab(shell.Tab));

        await shell.Tab.InvokeAsync(() => shell.Tab.Find("button[aria-label=Overview]").ClickAsync(new()));
        Assert.Equal(new PaneDestination(WeatherPaneView.PaneId), shell.Navigations[^1]);
        shell.Go(shell.Navigations[^1]);
        Assert.Equal("Overview", SelectedTab(shell.Tab));
        Assert.NotNull(shell.Tab.Find(".weather-overview__place"));
    }

    [Theory]
    [InlineData("999")]
    [InlineData("03")]
    [InlineData("not-a-place")]
    public async Task UnknownPlaceLinksShowTheUnavailableStateWithoutReadsOrWrites(string placeId)
    {
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Leeds, null, false));
        await using var context = CreateContext(inputs);
        var shell = new RoutedWeather(context, new(WeatherPaneView.PaneId, ItemId: placeId));

        var state = shell.Tab.Find("[data-state=weather-place-unavailable]");
        Assert.Contains("This place isn't available.", state.TextContent);
        Assert.Null(SelectedTab(shell.Tab));
        Assert.Empty(inputs.Reads);
        Assert.Empty(shell.Tab.FindAll("[aria-labelledby=weather-manage-title], [aria-labelledby=weather-conditions-title], .weather-overview__place"));
        Assert.Equal(2, inputs.Places.Count);

        await shell.Tab.InvokeAsync(() => state.QuerySelector("button")!.ClickAsync(new()));
        Assert.Equal(new PaneDestination(WeatherPaneView.PaneId), Assert.Single(shell.Navigations));
        shell.Go(shell.Navigations[^1]);
        Assert.Equal("Home", SelectedTab(shell.Tab));
        Assert.Empty(shell.Tab.FindAll("[data-state=weather-place-unavailable]"));
    }

    [Fact]
    public async Task ALinkWaitsForSavedPlacesAndANewerLinkReplacesItsPendingDetails()
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var maine = new TaskCompletionSource<WeatherReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false), new(Leeds, null, false))
        {
            ListGate = () => listed.Task,
            ReadOverride = location => location.Id == Maine.Id ? maine.Task
                : Task.FromResult(WeatherFakes.Report(Estimate with { Temperature = location.Id })),
        };
        await using var context = CreateContext(inputs);
        var shell = new RoutedWeather(context, WeatherPaneView.Place(Maine.Id));
        Assert.Empty(shell.Tab.FindAll("[data-state=weather-place-unavailable]"));

        await shell.Tab.InvokeAsync(listed.SetResult);
        shell.Tab.WaitForAssertion(() => Assert.Equal("Portland", SelectedTab(shell.Tab)));
        Assert.NotNull(shell.Tab.Find("[data-state=weather-loading]"));

        shell.Go(WeatherPaneView.Place(Leeds.Id));
        await shell.Tab.InvokeAsync(() => maine.SetResult(WeatherFakes.Report(Estimate with { Temperature = 40 })));
        Assert.Equal("Leeds", SelectedTab(shell.Tab));
        Assert.Equal("3 °C", shell.Tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);

        // A saved place removed in Settings is no longer readable through an old link.
        await inputs.RemoveAsync(Leeds.Id, default);
        await ReloadAsync(shell.Tab, context, WeatherPaneView.SavedPlacesChanged);
        Assert.NotNull(shell.Tab.Find("[data-state=weather-place-unavailable]"));
        await Button(shell.Tab, "Back to Weather");
        Assert.Equal(new PaneDestination(WeatherPaneView.PaneId), shell.Navigations[^1]);
        shell.Go(shell.Navigations[^1]);
        Assert.Empty(shell.Tab.FindAll("[data-state=weather-place-unavailable]"));
        Assert.Equal("Home", SelectedTab(shell.Tab));
    }

    [Fact]
    public async Task RemovingAPlaceFromSettingsDoesNotOverrideANewerLink()
    {
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Leeds, null, false));
        await using var context = CreateContext(inputs);
        var shell = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather", ItemId: Leeds.Id.ToString()));
        var reload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inputs.ListGate = () => reload.Task;
        await Button(shell.Tab, "Remove place");
        var remove = Button(shell.Tab, "Confirm removal");
        shell.Go(new PaneDestination(ConnectionRoutes.PaneId, "weather", ItemId: Oregon.Id.ToString()));
        await shell.Tab.InvokeAsync(reload.SetResult);
        await remove;
        Assert.Empty(shell.Navigations);
        Assert.Equal("Home", shell.Tab.Find("#weather-place-label").GetAttribute("value"));
        Assert.Equal(Oregon.Id, Assert.Single(inputs.Places).Location.Id);
    }

    private static WorkItemProgress Job(string id, WorkItemStatus status, string message = "") =>
        new(id, WeatherPaneView.RefreshSource, WeatherPaneView.RefreshTitle, status, 0, message, Now, [], [], WeatherPaneView.RefreshKind);

    private static void SetJobs(IRenderedComponent<WeatherTab> tab, params WorkItemProgress[] jobs) =>
        tab.Render(parameters => parameters.Add(component => component.Context, new([.. jobs], null, default, default, OwnerId: OwnerId)));

    private static string[] TabNames(IRenderedComponent<WeatherTab> tab) =>
        [.. tab.FindAll(".weather-tabs__name").Select(name => name.TextContent)];

    private static double MapPercent(IElement element, string property)
    {
        var entry = element.GetAttribute("style")!.Split(';')
            .Single(part => part.StartsWith($"{property}:", StringComparison.Ordinal));
        return double.Parse(entry.AsSpan((property.Length + 1)..^1), CultureInfo.InvariantCulture);
    }

    private static string? SelectedTab(IRenderedComponent<WeatherTab> tab) =>
        tab.FindAll(".weather-tabs__tab[aria-current=true] .weather-tabs__name").SingleOrDefault()?.TextContent;

    // Find and click on the renderer's dispatcher, so a pending async render can't replace the handler in between.
    private static Task SelectTab(IRenderedComponent<WeatherTab> tab, string name) => tab.InvokeAsync(() =>
        tab.FindAll(".weather-tabs__tab").Single(button => button.GetAttribute("aria-label")!.StartsWith(name, StringComparison.Ordinal))
            .ClickAsync(new()));

    private static Task Button<T>(IRenderedComponent<T> tab, string name) where T : IComponent => tab.InvokeAsync(() =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == name).ClickAsync(new()));

    private static IRenderedComponent<WeatherTab> Render(BunitContext context) => context.Render<WeatherTab>(parameters => parameters
        .Add(tab => tab.Title, "Weather")
        .Add(tab => tab.Context, new([], null, default, default, OwnerId: OwnerId)));

    private static IRenderedComponent<WeatherPlacesSettingsTab> RenderSearchControls(BunitContext context)
    {
        context.StubPaneShell("weather-search", "weather-search-results");
        context.ComponentFactories.AddStub<WeatherPlaceSearch>();
        context.ComponentFactories.AddStub<WeatherSearchResults>();
        return new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
    }

    private static WeatherSearchControl SearchModel(IRenderedComponent<WeatherPlacesSettingsTab> tab) =>
        tab.ControlModel<WeatherPlaceSearch, WeatherSearchControl>();

    private static WeatherSearchResultsControl SearchResults(IRenderedComponent<WeatherPlacesSettingsTab> tab) =>
        tab.ControlModel<WeatherSearchResults, WeatherSearchResultsControl>();

    private static WeatherUnitControl UnitModel(IRenderedComponent<WeatherPlacesSettingsTab> tab) =>
        tab.ControlModel<WeatherUnitPicker, WeatherUnitControl>();

    private static Task ReloadAsync(IRenderedComponent<WeatherTab> tab, BunitContext context, ChangeTopic topic) =>
        tab.InvokeAsync(() => ((FakeOwnerChanges)context.Services.GetRequiredService<IOwnerChanges>()).Publish(OwnerId, topic));

    /// <summary>Stands in for the dashboard shell: records links the pane follows and applies history entries.</summary>
    private sealed class RoutedWeather
    {
        private readonly IRenderedComponent<CascadingValue<PaneNavigation>> _root;
        private readonly PaneViewContext _context = new([], null, default, default, OwnerId: OwnerId);

        public RoutedWeather(BunitContext context, PaneDestination start) =>
            _root = context.Render<CascadingValue<PaneNavigation>>(parameters => Set(parameters, start));

        public List<PaneDestination> Navigations { get; } = [];

        public IRenderedComponent<WeatherTab> Tab => _root.FindComponent<WeatherTab>();

        public void Go(PaneDestination destination) => _root.Render(parameters => Set(parameters, destination));

        private void Set(ComponentParameterCollectionBuilder<CascadingValue<PaneNavigation>> parameters, PaneDestination destination) =>
            parameters.Add(cascade => cascade.Value, new PaneNavigation(destination,
                    EventCallback.Factory.Create<PaneDestination>(this, Navigations.Add)))
                .AddChildContent<WeatherTab>(child => child.Add(tab => tab.Title, "Weather").Add(tab => tab.Context, _context));
    }

    private sealed class RoutedSettings
    {
        private readonly IRenderedComponent<CascadingValue<PaneNavigation>> _root;
        private PaneViewContext _context;
        private PaneDestination _destination;

        public RoutedSettings(BunitContext context, PaneDestination start)
        {
            _context = new([], null, default, default, OwnerId: OwnerId);
            _destination = start;
            _root = context.Render<CascadingValue<PaneNavigation>>(parameters => Set(parameters, start));
        }

        public List<PaneDestination> Navigations { get; } = [];

        public IRenderedComponent<WeatherPlacesSettingsTab> Tab => _root.FindComponent<WeatherPlacesSettingsTab>();

        public void Go(PaneDestination destination)
        {
            _destination = destination;
            _root.Render(parameters => Set(parameters, destination));
        }

        public void SetJobs(params WorkItemProgress[] jobs)
        {
            _context = _context with { WorkItems = jobs };
            Go(_destination);
        }

        private void Set(ComponentParameterCollectionBuilder<CascadingValue<PaneNavigation>> parameters, PaneDestination destination) =>
            parameters.Add(cascade => cascade.Value, new PaneNavigation(destination,
                    EventCallback.Factory.Create<PaneDestination>(this, Navigations.Add)))
                .AddChildContent<WeatherPlacesSettingsTab>(child =>
                    child.Add(tab => tab.Title, "Weather places").Add(tab => tab.Context, _context));
    }

    private static BunitContext CreateContext(WeatherInputsFake inputs, FakeTimeProvider? clock = null,
        IAgentOrchestratorService? orchestrator = null, IUserProviders? providers = null, bool? customaryUnits = null)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        if (providers is null)
        {
            providers = Substitute.For<IUserProviders>();
            providers.ListAsync(Arg.Any<CancellationToken>()).Returns(new IntegrationProviderChoice[] { new(SearchProvider, true) });
        }
        context.Services.AddLogging().AddSingleton<IWeatherPaneInputs>(inputs).AddSingleton<IWeatherSettingsInputs>(inputs)
            .AddSingleton<IBrowserLocalePreferences>(new FakeBrowserLocalePreferences(customaryUnits))
            .AddSingleton(providers)
            .AddSingleton<TimeProvider>(clock ?? new(Now)).AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton(orchestrator ?? Substitute.For<IAgentOrchestratorService>())
            .AddSingleton(new PaneRoutes([new WeatherPaneView(),
                new TayOs.Components.Panes.Settings.ConnectionsPaneView()]))
            .AddSingleton<IOwnerChanges>(new FakeOwnerChanges(OwnerId));
        context.AddCurrentUser();
        return context;
    }
}
