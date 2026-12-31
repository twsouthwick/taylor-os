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
        // Arrange
        var providers = Substitute.For<IUserProviders>();
        providers.ListAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<IntegrationProviderChoice>());
        await using var context = CreateContext(new(), providers: providers);

        // Act
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;

        // Assert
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
        // Arrange
        var inputs = new WeatherInputsFake();
        var jobs = Substitute.For<IAgentOrchestratorService>();
        jobs.QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<WorkItemProgress>(new InvalidOperationException()));
        await using var context = CreateContext(inputs, orchestrator: jobs);
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        await tab.Find("#weather-query").InputAsync("Portland");
        await tab.Find("#weather-query").Closest("form")!.SubmitAsync();
        await tab.FindAll(".weather-result")[0].ClickAsync(new());

        // Act
        await Button(tab, "Save Portland");

        // Assert
        Assert.True(Assert.Single(inputs.Places).IsDefault);
        Assert.Contains("Use Refresh in Weather", tab.Find("[data-state=weather-place-saved]").TextContent);
    }

    [Fact]
    public async Task PendingForecastNeverRendersAnUnavailableTemperature()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);

        // Act
        var tab = RenderWithQueuedRefresh(context);

        // Assert
        Assert.Contains("Loading forecast", tab.Find("[data-state=weather-loading]").TextContent);
        Assert.DoesNotContain("Temperature unavailable", tab.Markup);
        Assert.Empty(inputs.Reads);
        Assert.Equal("Manage places", tab.Find("a[href='./connections/weather']").TextContent.Trim());
    }

    [Fact]
    public async Task CompletingThePendingRefreshReplacesTheLoadingNoticeWithConditions()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        var tab = RenderWithQueuedRefresh(context);
        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Weather = WeatherFakes.Report() };

        // Act
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));

        // Assert
        Assert.NotNull(tab.Find("#weather-conditions-title"));
        Assert.Empty(tab.FindAll("[data-state=weather-loading]"));
    }

    [Fact]
    public async Task OpeningSavedWeatherUsesCachedReadingsBeforeStartingLiveReads()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", true));
        inputs.Latest[Oregon.Id] = new(WeatherFakes.Report(), false, WeatherFakes.Alerts(), false, WeatherFakes.Radar(), false);
        await using var context = CreateContext(inputs);

        // Act
        var routed = new RoutedWeather(context, WeatherPaneView.Place(Oregon.Id));

        // Assert
        Assert.Contains("Home", routed.Tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.Empty(inputs.Reads);
        Assert.Empty(inputs.AlertReads);
        Assert.Empty(inputs.RadarReads);
    }

    [Fact]
    public async Task PlacesAreTabsWithTheDefaultFirst()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false), new(Leeds, null, false), new(Anchorage, null, false));
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal(["Overview", "Home", "Portland", "Leeds", "Anchorage"],
            TabNames(tab));
        Assert.Equal("Home", SelectedTab(tab));
        Assert.Equal("Home (Portland, Oregon, United States), default place", tab.FindAll(".weather-tabs__tab")[1].GetAttribute("aria-label"));
        Assert.Equal([Oregon.Id], inputs.Reads);
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Contains("View weather"));
    }

    [Theory]
    [InlineData("Leeds", "3 °C", false)]
    [InlineData("Home", "1 °C", true)]
    public async Task SwitchingTabsShowsTheSelectedPlacesWeatherWithoutRereadingIt(string place, string temperature, bool revisit)
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Leeds, null, false))
        {
            ReadOverride = location => Task.FromResult(WeatherFakes.Report(Estimate with { Temperature = location.Id })),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        if (revisit)
            await SelectTab(tab, "Leeds");

        // Act
        await SelectTab(tab, place);

        // Assert
        Assert.Equal(place, SelectedTab(tab));
        Assert.Equal(temperature, tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);
        Assert.Equal([Oregon.Id, Leeds.Id], inputs.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingAPlaceThroughProviderSettingsClearsItsVisibleReadings(bool providerChanged)
    {
        // Arrange
        var sample = new WeatherLocation(0, "Sample Weather Place", null, null, 0, 0);
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(sample, null, false));
        inputs.Latest[sample.Id] = PlaceReadings.None with { Weather = WeatherFakes.Report() };
        await using var context = CreateContext(inputs);
        var routed = new RoutedWeather(context, WeatherPaneView.Place(sample.Id));
        var tab = routed.Tab;
        var selectedBeforeRemoval = SelectedTab(tab);
        var detailBeforeRemoval = tab.Find("[aria-labelledby=weather-conditions-title]").TextContent;
        await inputs.RemoveAsync(sample.Id, default);

        // Act
        await ReloadAsync(tab, context, providerChanged ? IUserProviders.Changed : IIntegrationProviderFeatures.Changed);

        // Assert
        Assert.Equal(sample.City, selectedBeforeRemoval);
        Assert.Contains(sample.City, detailBeforeRemoval);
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
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", false), new SavedWeatherPlace(Leeds, null, false));
        inputs.Latest[Oregon.Id] = PlaceReadings.None with
        {
            Weather = WeatherFakes.Report(Estimate with { Condition = TayOs.Weather.WeatherCondition.Rain }),
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("storm", AlertSeverity.Severe, Now.AddHours(1))),
        };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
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
    }

    [Theory]
    [InlineData(false, "Home", "Home (Portland, Oregon, United States)")]
    [InlineData(true, "Family", "Family (Leeds, England, United Kingdom)")]
    public async Task TheOverviewListOpensAPlaceEvenWhenTheMapIsUnavailable(bool mapUnavailable, string name, string displayName)
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", false), new SavedWeatherPlace(Leeds, "Family", false));
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        if (mapUnavailable)
            await tab.Find(".weather-overview__outline").TriggerEventAsync("onerror", EventArgs.Empty);
        var place = tab.FindAll(".weather-overview__place").Single(row => row.TextContent.Contains(displayName));

        // Act
        await place.ClickAsync(new());

        // Assert
        Assert.Equal(name, SelectedTab(tab));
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
        // Arrange
        var alert = WeatherFakes.Alert("storm", AlertSeverity.Severe, Now.AddHours(3), Now.AddHours(4)) with
        {
            Event = "Winter Storm Warning",
            Headline = "WINTER STORM WARNING ISSUED DECEMBER 22 BY NWS PORTLAND OR. HEAVY SNOW EXPECTED.",
        };
        var mixed = WeatherFakes.Alert("wind", AlertSeverity.Moderate, Now.AddHours(2)) with { Headline = "Wind Advisory for the COAST" };
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Alerts = WeatherFakes.Alerts(alert, mixed) };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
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
    public async Task NearbyPlacesAcrossTheDateLineShareOneClusterAtTheSameScaleAsOnePlace()
    {
        // Arrange
        var inputs = DateLinePlaces();
        var west = inputs.Places[0].Location;
        await using var one = CreateContext(new());
        var single = one.Render<WeatherOverview>(parameters => parameters
            .Add(overview => overview.Context, new([], null, default, default, OwnerId: OwnerId))
            .Add(overview => overview.Model, new([new(west, "West", "West", "1 °C", false, null)], default)));
        await using var several = CreateContext(inputs);

        // Act
        var tab = Render(several);

        // Assert
        var cluster = Assert.Single(tab.FindAll(".weather-overview__pin"));
        Assert.InRange(MapPercent(cluster, "left"), 47, 53);
        Assert.InRange(MapPercent(cluster, "top"), 47, 53);
        Assert.Equal("3 places nearby: West, East, Third", cluster.GetAttribute("aria-label"));
        Assert.Equal("false", cluster.GetAttribute("aria-expanded"));
        Assert.Empty(tab.FindAll(".weather-overview__cluster"));
        var outlines = tab.FindAll(".weather-overview__outline");
        Assert.Equal(2, outlines.Count);
        Assert.Equal(MapPercent(single.Find(".weather-overview__outline"), "width"), MapPercent(outlines[0], "width"));
    }

    [Fact]
    public async Task ExpandingAMapClusterListsItsPlaces()
    {
        // Arrange
        await using var context = CreateContext(DateLinePlaces());
        var tab = Render(context);

        // Act
        await tab.Find(".weather-overview__pin").ClickAsync(new());

        // Assert
        Assert.Equal("true", tab.Find(".weather-overview__pin").GetAttribute("aria-expanded"));
        var places = tab.FindAll(".weather-overview__cluster-place");
        Assert.Equal(["West", "East", "Third"], places.Select(place => place.QuerySelector("strong")!.TextContent));
    }

    [Fact]
    public async Task SelectingAPlaceFromAMapClusterOpensItsWeather()
    {
        // Arrange
        await using var context = CreateContext(DateLinePlaces());
        var tab = Render(context);
        await tab.Find(".weather-overview__pin").ClickAsync(new());

        // Act
        await tab.FindAll(".weather-overview__cluster-place")[1].ClickAsync(new());

        // Assert
        Assert.Equal("East", SelectedTab(tab));
    }

    [Fact]
    public async Task OverviewFitsContinentsAndShowsUnavailableTemperaturesWithoutReadingTheProviders()
    {
        // Arrange
        var cape = new WeatherLocation(5, "Cape Town", null, "South Africa", -33.92, 18.42);
        var inputs = new WeatherInputsFake(new(Oregon, null, false), new(Leeds, null, false), new(cape, null, false));
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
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
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", false), new SavedWeatherPlace(Leeds, null, false));
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        inputs.Latest[Oregon.Id] = OverviewReadings();

        // Act
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));

        // Assert
        Assert.EndsWith("0 °C, Severe alert", OverviewPinLabel(tab, "Home"));
        Assert.Contains("Severe alert", tab.Find(".weather-overview__place").TextContent);
        Assert.Empty(inputs.Reads);
    }

    [Fact]
    public async Task TheOverviewPinFallsBackToTheNextSeverityWhenAnAlertExpires()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", false), new SavedWeatherPlace(Leeds, null, false));
        inputs.Latest[Oregon.Id] = OverviewReadings();
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        tab.WaitForState(() => OverviewPinLabel(tab, "Home").EndsWith("Severe alert", StringComparison.Ordinal));

        // Act
        clock.Advance(TimeSpan.FromMinutes(2));

        // Assert
        tab.WaitForAssertion(() => Assert.EndsWith("Minor alert", OverviewPinLabel(tab, "Home")));
    }

    [Fact]
    public async Task MapAssetFailureLeavesTheAccessiblePlaceListUsable()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Leeds, "Family", false), new SavedWeatherPlace(Oregon, null, false));
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        // Act
        await tab.Find(".weather-overview__outline").TriggerEventAsync("onerror", EventArgs.Empty);

        // Assert
        Assert.Empty(tab.FindAll(".weather-overview__map"));
        Assert.Contains("The map is unavailable", tab.Find("[role=status][data-state=weather-overview-map-unavailable]").TextContent);
        var place = tab.Find(".weather-overview__place");
        Assert.Contains("Family (Leeds, England, United Kingdom)", place.TextContent);
    }

    [Fact]
    public async Task ALateReadForAnotherTabDoesNotReplaceTheSelectedPlacesWeather()
    {
        // Arrange
        var (inputs, late) = CreatePendingOregonRead();
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        tab.WaitForState(() => tab.FindAll("[data-state=weather-loading]").Count == 1);
        await SelectTab(tab, "Portland, Maine");
        var renders = tab.RenderCount;

        // Act
        await tab.InvokeAsync(() => late.SetResult(WeatherFakes.Report(Estimate with { Temperature = 15 })));

        // Assert
        // The late read resumes on the renderer after SetResult returns.
        tab.WaitForState(() => tab.RenderCount > renders);
        var detail = tab.Find("[aria-labelledby=weather-conditions-title]");
        Assert.Contains("Portland, Maine", detail.TextContent);
        Assert.Equal("3 °C", detail.QuerySelector("dd")?.TextContent);
    }

    [Fact]
    public async Task ReturningToATabShowsTheReadingThatFinishedInTheBackground()
    {
        // Arrange
        var (inputs, late) = CreatePendingOregonRead();
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        await SelectTab(tab, "Portland, Maine");
        var renders = tab.RenderCount;
        await tab.InvokeAsync(() => late.SetResult(WeatherFakes.Report(Estimate with { Temperature = 15 })));
        tab.WaitForState(() => tab.RenderCount > renders);

        // Act
        await SelectTab(tab, "Portland, Oregon");

        // Assert
        Assert.Equal("15 °C", tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);
    }

    private static (WeatherInputsFake Inputs, TaskCompletionSource<WeatherReport> Late) CreatePendingOregonRead()
    {
        var late = new TaskCompletionSource<WeatherReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false))
        {
            ReadOverride = location => location.Id == Oregon.Id ? late.Task
                : Task.FromResult(WeatherFakes.Report(Estimate with { Temperature = 3 })),
        };
        return (inputs, late);
    }

    [Fact]
    public async Task ReopensOnTheLastViewedPlace()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        context.JSInterop.Setup<string?>("localStorage.getItem", LastViewedKey).SetResult(Maine.Id.ToString());

        // Act
        var tab = Render(context);

        // Assert
        // Places that share a city name add the region to tell them apart.
        Assert.Equal(["Overview", "Portland, Oregon", "Portland, Maine"], TabNames(tab));
        Assert.Equal("Portland, Maine", SelectedTab(tab));
        // The default isn't read first only to be replaced by the restored place.
        Assert.Equal([Maine.Id], inputs.Reads);
    }

    [Fact]
    public async Task SelectingAnotherPlaceRemembersIt()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        context.JSInterop.Setup<string?>("localStorage.getItem", LastViewedKey).SetResult(Maine.Id.ToString());
        var saved = context.JSInterop.SetupVoid("localStorage.setItem", LastViewedKey, Oregon.Id.ToString()).SetVoidResult();
        var tab = Render(context);
        tab.WaitForState(() => SelectedTab(tab) == "Portland, Maine");

        // Act
        await SelectTab(tab, "Portland, Oregon");

        // Assert
        Assert.Single(saved.Invocations);
    }

    [Fact]
    public async Task TheLastViewedPlaceIsKeptUntilSavedPlacesFinishLoading()
    {
        // Arrange
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false)) { ListGate = () => listed.Task };
        await using var context = CreateContext(inputs);
        context.JSInterop.Setup<string?>("localStorage.getItem", LastViewedKey).SetResult(Maine.Id.ToString());
        var tab = Render(context);
        var tabsWhileLoading = TabNames(tab);

        // Act
        await tab.InvokeAsync(listed.SetResult);

        // Assert
        Assert.Empty(tabsWhileLoading);
        tab.WaitForAssertion(() => Assert.Equal("Portland, Maine", SelectedTab(tab)));
        Assert.Equal([Maine.Id], inputs.Reads);
    }

    [Fact]
    public async Task ALiveReadThatFinishesAfterARefreshDoesNotReplaceTheRefreshedReading()
    {
        // Arrange
        var live = new TaskCompletionSource<WeatherReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { ReadOverride = _ => live.Task };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        tab.WaitForState(() => tab.FindAll("[data-state=weather-loading]").Count == 1);
        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Weather = WeatherFakes.Report(Estimate with { Temperature = 21 }) };
        SetJobs(tab, Job("refresh", WorkItemStatus.Running, "Refreshed 1 of 2 places."));
        tab.WaitForState(() => tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent == "21 °C");
        var renders = tab.RenderCount;

        // Act
        await tab.InvokeAsync(() => live.SetResult(WeatherFakes.Report(Estimate with { Temperature = 4 })));

        // Assert
        tab.WaitForState(() => tab.RenderCount > renders);
        Assert.Equal("21 °C", tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);
    }

    [Fact]
    public async Task ThePlaceStripKeepsTheCurrentTabInViewWhenTabsChangeWithoutANewSelection()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false), new(Leeds, null, false));
        await using var context = CreateContext(inputs);
        var strip = context.JSInterop.SetupModule("./_content/TayOs.Panes/weather/tabs.js");
        strip.SetupVoid("track", _ => true).SetVoidResult();
        var reveal = strip.SetupVoid("reveal", _ => true);
        reveal.SetVoidResult();
        var tab = Render(context);
        tab.WaitForState(() => reveal.Invocations.Count > 0);
        var initialCount = reveal.Invocations.Count;
        await SelectTab(tab, "Leeds");
        tab.WaitForState(() => reveal.Invocations.Count > initialCount);
        var count = reveal.Invocations.Count;
        // Renaming a place can widen or reorder tabs without changing the selection or the number of places.
        await inputs.RenameAsync(Maine.Id, "A much longer name for the second Portland", default);

        // Act
        await ReloadAsync(tab, context, WeatherPaneView.SavedPlacesChanged);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(count + 1, reveal.Invocations.Count));
        Assert.Equal("Leeds", SelectedTab(tab));
    }

    [Fact]
    public async Task SelectingAnotherPlaceRevealsItsTab()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false), new(Leeds, null, false));
        await using var context = CreateContext(inputs);
        var strip = context.JSInterop.SetupModule("./_content/TayOs.Panes/weather/tabs.js");
        strip.SetupVoid("track", _ => true).SetVoidResult();
        var reveal = strip.SetupVoid("reveal", _ => true).SetVoidResult();
        var tab = Render(context);
        tab.WaitForState(() => reveal.Invocations.Count > 0);
        var count = reveal.Invocations.Count;

        // Act
        await SelectTab(tab, "Leeds");

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(count + 1, reveal.Invocations.Count));
    }

    [Fact]
    public async Task ALongPlaceNameIsTruncatedWithItsFullNameAvailable()
    {
        // Arrange
        var label = new string('L', SavedWeatherPlace.MaxLabelLength);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, label, true), new SavedWeatherPlace(Maine, null, false));
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        var button = tab.Find(".weather-tabs__tab[aria-current=true]");
        Assert.Equal(label, button.QuerySelector(".weather-tabs__name")!.TextContent);
        Assert.Equal($"{label} (Portland, Oregon, United States)", button.GetAttribute("title"));
        Assert.StartsWith($"{label} (Portland, Oregon, United States)", button.GetAttribute("aria-label"));
    }

    [Fact]
    public async Task RenamingTheDefaultPlaceUpdatesItsRowAndRemovalLabel()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        var routed = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather", ItemId: Oregon.Id.ToString()));
        var tab = routed.Tab;
        await tab.Find("#weather-place-label").InputAsync("West coast");

        // Act
        await tab.Find("[aria-labelledby=weather-manage-title] form").SubmitAsync();

        // Assert
        Assert.Contains("West coast", tab.Find("[aria-labelledby=weather-saved-title]").TextContent);
        Assert.Equal("Remove place: West coast", tab.Find(".action-confirmation button").GetAttribute("aria-label"));
    }

    [Fact]
    public async Task RemovingTheDefaultDoesNotAutomaticallyChooseAnotherPlace()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, "West coast", true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        var routed = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather", ItemId: Oregon.Id.ToString()));
        var tab = routed.Tab;
        await Button(tab, "Remove place");

        // Act
        await Button(tab, "Confirm removal");

        // Assert
        Assert.Equal(ConnectionRoutes.List, Assert.Single(routed.Navigations));
        Assert.Empty(tab.FindAll("a[aria-label='Manage West coast']"));
        Assert.False(Assert.Single(inputs.Places).IsDefault);
    }

    [Fact]
    public async Task APlaceCanBeSetAsDefaultWhenNoneIsSelected()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Maine, null, false));
        await using var context = CreateContext(inputs);
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather", ItemId: Maine.Id.ToString())).Tab;

        // Act
        await tab.Find("button[aria-label='Set Portland, Maine, United States as default']").ClickAsync(new());

        // Assert
        Assert.True(Assert.Single(inputs.Places).IsDefault);
        Assert.Contains("Default", tab.Find("[aria-labelledby=weather-saved-title]").TextContent);
        Assert.Empty(inputs.Reads);
    }

    [Fact]
    public async Task MakingAPlaceDefaultMovesItToTheFrontOfTheSettingsList()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, "Work", false));
        await using var context = CreateContext(inputs);
        var tab = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        string[] ManageLinks() => tab.FindAll("[aria-labelledby=weather-saved-title] a")
            .Select(link => link.GetAttribute("aria-label")!).ToArray();
        var before = ManageLinks();

        // Act
        await tab.Find("button[aria-label='Set Work as default']").ClickAsync(new());

        // Assert
        Assert.Equal(["Manage Home", "Manage Work"], before);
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
        var refresh = tab.PaneControls().OfType<PaneButtonControl>().Single(control => control.Button.Kind == PaneActionKind.Refresh);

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
    public async Task ConditionsDistinguishRealZeroFromMissingValues()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        var conditions = tab.Find("[aria-labelledby=weather-conditions-title]");
        Assert.Contains("As of 07:15", conditions.TextContent);
        Assert.DoesNotContain("Model estimates", conditions.TextContent);
        Assert.Equal(Estimate.ModelTime.ToString("O"), conditions.QuerySelector("time")?.GetAttribute("datetime"));
        Assert.Equal(["10 °C", "Unavailable", "12 °C", "4 °C", "8 km/h", "91 %", "0 mm"],
            conditions.QuerySelectorAll("dd").Select(reading => reading.TextContent));
        Assert.DoesNotContain("Stale", conditions.TextContent);
    }

    [Fact]
    public async Task ConditionsAgeInPlaceWithoutAnotherRead()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);

        // Act
        clock.Advance(TimeSpan.FromMinutes(15));

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("Stale", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent));
        Assert.Single(inputs.Reads);
    }

    [Fact]
    public async Task MissingRefreshedConditionsReplaceAStaleReading()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        clock.Advance(TimeSpan.FromMinutes(15));
        tab.WaitForState(() => tab.Find("[aria-labelledby=weather-conditions-title]").TextContent.Contains("Stale"));
        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Weather = inputs.Report with { Current = null } };

        // Act
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));

        // Assert
        var conditions = tab.Find("[aria-labelledby=weather-conditions-title]");
        Assert.NotNull(tab.Find("[data-state=weather-unavailable]"));
        Assert.DoesNotContain("Stale", conditions.TextContent);
        Assert.Empty(conditions.QuerySelectorAll("time, dd"));
    }

    [Fact]
    public async Task ConditionsTakeTodaysHighAndLowFromThePlacesCurrentDay()
    {
        // Arrange
        var forecast = WeatherFakes.Forecast;
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Report = WeatherFakes.Report(forecast: forecast with { Days = [forecast.Days[1]] }),
        };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        var labels = tab.FindAll("[aria-labelledby=weather-conditions-title] dt").Select(dt => dt.TextContent.Trim()).ToArray();
        Assert.Equal(["Temperature", "Feels like", "Wind", "Humidity", "Precipitation"], labels);
    }

    [Fact]
    public async Task ForecastShowsPlaceTimesAndMissingValues()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        var forecast = tab.Find("[aria-labelledby=weather-forecast-title]");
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
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        context.JSInterop.SetupModule("./_content/TayOs.Panes/weather/device.js").Setup<string?>("getTimeZone").SetResult(device);

        // Act
        var tab = Render(context);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(label,
            tab.Find("[aria-labelledby=weather-forecast-title]").QuerySelector(".weather-forecast__zone")?.TextContent));
        Assert.DoesNotContain("Retrieved", tab.Find("[aria-labelledby=weather-forecast-title]").TextContent);
    }

    [Fact]
    public async Task ReaderCreditsOnlyItsReadingSources()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("warn", AlertSeverity.Severe, Now.AddHours(1))),
        };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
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
        // Arrange
        var credit = new WeatherCredit("Example Weather", "https://weather.example.com/", "CC0", "https://example.com/licence");
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Leeds, null, true))
        {
            Report = WeatherFakes.Report() with { Credit = credit },
            Alerts = new(Now, AlertCoverage.NotCovered, []),
            Radar = new(Now, RadarCoverage.NotCovered, [], null),
        };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        var credits = Assert.Single(tab.FindAll("[aria-labelledby=weather-credits-title]"));
        Assert.Equal(["Weather data by Example Weather", "CC0"], credits.QuerySelectorAll("a").Select(link => link.TextContent));
        Assert.Equal([credit.SourceUrl, credit.LicenceUrl], credits.QuerySelectorAll("a").Select(link => link.GetAttribute("href")));
    }

    [Fact]
    public async Task ForecastKeepsRepeatedFallBackHoursInOrderAndDistinct()
    {
        // Arrange
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var firstOne = new DateTimeOffset(2026, 11, 1, 5, 0, 0, TimeSpan.Zero);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Maine, null, true))
        {
            Report = WeatherFakes.Report(forecast: new(eastern,
                [new(firstOne, 6, null, null, null), new(firstOne.AddHours(1), 5, null, null, null), new(firstOne.AddHours(2), 4, null, null, null)], [])),
        };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        var forecast = tab.Find("[aria-labelledby=weather-forecast-title]");
        Assert.Equal(["01:00 (UTC-04:00)", "01:00 (UTC-05:00)", "02:00"], WeatherFakes.GraphHours(forecast).Select(cell => cell[1]));
        Assert.Contains("unavailable", forecast.QuerySelector("[data-state=weather-daily-unavailable]")!.TextContent);
    }

    [Fact]
    public async Task TheReaderUsesTheSavedUnitsWithoutShowingTheSettingsPicker()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Unit = TemperatureUnit.Fahrenheit };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal(["50 °F", "Unavailable", "54 °F", "39 °F", "5 mph", "91 %", "0 in"],
            tab.FindAll("[aria-labelledby=weather-conditions-title] dd").Select(dd => dd.TextContent));
        Assert.Equal(["Tue 22 Dec", "08:00", "Condition unavailable", "Temperature 50 °F", "Precipitation chance 40 %", "Wind 5 mph", "Gusts 12 mph"],
            WeatherFakes.GraphHours(tab.Find("[aria-labelledby=weather-forecast-title]"))[0]);
        Assert.Empty(tab.FindAll("input[value=Fahrenheit]"));
    }

    [Fact]
    public async Task TheSettingsPickerChecksTheSavedUnit()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Unit = TemperatureUnit.Fahrenheit };
        await using var context = CreateContext(inputs);

        // Act
        var settings = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;

        // Assert
        Assert.True(settings.Find("input[value=Fahrenheit]").HasAttribute("checked"));
    }

    [Fact]
    public async Task PreferenceChangedInSettingsUpdatesReaderConditionsAndForecast()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Unit = TemperatureUnit.Fahrenheit };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        var settings = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather")).Tab;
        var originalReadings = tab.FindAll("[aria-labelledby=weather-conditions-title] dd").Select(dd => dd.TextContent).ToArray();
        await settings.Find("input[value=Celsius]").ClickAsync(new());

        // Act
        await ReloadAsync(tab, context, WeatherPaneView.PreferencesChanged);

        // Assert
        Assert.Equal(["50 °F", "Unavailable", "54 °F", "39 °F", "5 mph", "91 %", "0 in"], originalReadings);
        Assert.Equal([TemperatureUnit.Celsius], inputs.UnitWrites);
        Assert.Equal("10 °C", tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);
        Assert.Equal("Temperature 10 °C", WeatherFakes.GraphHours(tab.Find("[aria-labelledby=weather-forecast-title]"))[0][3]);
        Assert.Single(inputs.Reads);
    }

    [Fact]
    public async Task MissingForecastIsDistinctFromCurrentConditions()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Report = new(Now, Estimate, null) };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.Contains("forecast is unavailable", tab.Find("[data-state=weather-forecast-unavailable]").TextContent);
        Assert.Empty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
    }

    [Fact]
    public async Task ForecastStillMarksAStaleReading()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)), clock);
        var tab = Render(context);
        var forecast = () => tab.Find("[aria-labelledby=weather-forecast-title]");
        var forecastBeforeAging = forecast().TextContent;

        // Act
        clock.Advance(TimeSpan.FromHours(1));

        // Assert
        Assert.DoesNotContain("Stale", forecastBeforeAging);
        tab.WaitForAssertion(() => Assert.Contains("Stale", forecast().QuerySelector(".weather-forecast__source")!.TextContent));
        Assert.DoesNotContain("Retrieved", forecast().TextContent);
    }

    [Fact]
    public async Task RadarShowsTheLatestFrameWithoutTimeText()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        var radar = tab.Find("[aria-labelledby=weather-radar-title]");
        Assert.Equal("/weather/radar/images/frame2", ShownFrame(tab));
        Assert.Equal("/weather/radar/images/base", radar.QuerySelector("img:not(.weather-radar__frame)")?.GetAttribute("src"));
        Assert.DoesNotContain("Latest", radar.TextContent);
        Assert.DoesNotContain("07:", radar.TextContent);
        Assert.Empty(radar.QuerySelectorAll("time, .weather-radar__frames, .weather-radar__time, .weather-radar__source"));
        Assert.Equal(["weather-radar__map weather-radar__toggle"], radar.QuerySelectorAll("button").Select(button => button.ClassName));
        Assert.Contains("Precipitation intensity", radar.QuerySelector("figure")!.TextContent);
        Assert.Empty(radar.QuerySelectorAll("[data-state]"));
        tab.WaitForAssertion(() => Assert.Equal("Pause precipitation radar around Portland, Oregon, United States", Toggle(tab).GetAttribute("aria-label")));
        Assert.Equal("button", Toggle(tab).GetAttribute("type"));
    }

    [Theory]
    [InlineData(false, "Play", "false")]
    [InlineData(true, "Pause", "true")]
    public async Task ClickingTheRadarMapChangesPlayback(bool paused, string action, string playing)
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new(new SavedWeatherPlace(Oregon, null, true)), clock);
        var tab = Render(context);
        WaitForRadarPlayback(tab);
        clock.Advance(RadarLatestHold);
        WaitForRadarFrame(tab, 0);
        if (paused)
            await Toggle(tab).ClickAsync(new());

        // Act
        await Toggle(tab).ClickAsync(new());

        // Assert
        Assert.Equal($"{action} precipitation radar around Portland, Oregon, United States", Toggle(tab).GetAttribute("aria-label"));
        Assert.Equal(playing, Toggle(tab).GetAttribute("data-playing"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RadarFramesOnlyAdvanceAfterPlaybackResumes(bool resumed)
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new(new SavedWeatherPlace(Oregon, null, true)), clock);
        var tab = Render(context);
        WaitForRadarPlayback(tab);
        clock.Advance(RadarLatestHold);
        WaitForRadarFrame(tab, 0);
        await Toggle(tab).ClickAsync(new());
        if (resumed)
            await Toggle(tab).ClickAsync(new());

        // Act
        clock.Advance(resumed ? RadarFrameInterval : RadarLatestHold * 3);

        // Assert
        if (resumed)
        {
            tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame1", ShownFrame(tab)));
            Assert.NotNull(tab.Find("[data-state=weather-radar-no-precipitation]"));
            Assert.Equal("Pause precipitation radar around Portland, Oregon, United States, no precipitation detected", Toggle(tab).GetAttribute("aria-label"));
            Assert.DoesNotContain("Delayed", tab.Find("[aria-labelledby=weather-radar-title]").TextContent);
        }
        else
        {
            Assert.Equal("/weather/radar/images/frame0", ShownFrame(tab));
        }
    }

    [Fact]
    public async Task RadarMarksDelayedReadingsWithoutAnotherProviderRead()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);

        // Act
        clock.Advance(TimeSpan.FromMinutes(20));

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("Delayed", tab.Find("[aria-labelledby=weather-radar-title]").TextContent));
        Assert.Single(inputs.RadarReads);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 0)]
    public async Task RadarLoopsByItselfAndHoldsTheLatestFrameLonger(int elapsedSteps, int expectedFrame)
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)), clock);
        var tab = Render(context);
        WaitForRadarPlayback(tab);
        TimeSpan[] intervals = [RadarFrameInterval, RadarLatestHold - RadarFrameInterval, RadarFrameInterval, RadarFrameInterval, RadarLatestHold];
        int[] frames = [2, 0, 1, 2, 0];
        for (var i = 0; i < elapsedSteps; i++)
        {
            clock.Advance(intervals[i]);
            WaitForRadarFrame(tab, frames[i]);
        }

        // Act
        clock.Advance(intervals[elapsedSteps]);

        // Assert
        Assert.Equal("true", Toggle(tab).GetAttribute("data-playing"));
        tab.WaitForAssertion(() => Assert.Equal($"/weather/radar/images/frame{expectedFrame}", ShownFrame(tab)));
    }

    [Fact]
    public async Task RenamingThePlaceKeepsRadarPaused()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", true));
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        WaitForRadarPlayback(tab);
        await Toggle(tab).ClickAsync(new());
        await inputs.RenameAsync(Oregon.Id, "West coast", default);

        // Act
        await ReloadAsync(tab, context, WeatherPaneView.SavedPlacesChanged);

        // Assert
        Assert.Contains("West coast", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.Equal("Play precipitation radar around West coast", Toggle(tab).GetAttribute("aria-label"));
        Assert.Equal("false", Toggle(tab).GetAttribute("data-playing"));
    }

    [Fact]
    public async Task RadarFramesDoNotAdvanceAfterRenamingAPausedPlace()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, "Home", true));
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        WaitForRadarPlayback(tab);
        await Toggle(tab).ClickAsync(new());
        await inputs.RenameAsync(Oregon.Id, "West coast", default);
        await ReloadAsync(tab, context, WeatherPaneView.SavedPlacesChanged);

        // Act
        clock.Advance(RadarLatestHold * 3);

        // Assert
        Assert.Equal("/weather/radar/images/frame2", ShownFrame(tab));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public async Task ReducedMotionKeepsRadarOnTheLatestFrameUntilPlayed(bool startPlayback, int expectedFrame)
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)), clock);
        var module = context.JSInterop.SetupModule("./_content/TayOs.Panes/weather/radar.js");
        module.Mode = JSRuntimeMode.Loose;
        module.Setup<bool>("prefersReducedMotion").SetResult(true);
        var tab = Render(context);
        tab.WaitForState(() => module.Invocations["observe"].Any());
        if (startPlayback)
            await Toggle(tab).ClickAsync(new());

        // Act
        clock.Advance(startPlayback ? RadarLatestHold : RadarLatestHold * 3);

        // Assert
        Assert.Single(module.Invocations["observe"]);
        Assert.StartsWith(startPlayback ? "Pause" : "Play", Toggle(tab).GetAttribute("aria-label"));
        Assert.Equal(startPlayback ? "true" : "false", Toggle(tab).GetAttribute("data-playing"));
        tab.WaitForAssertion(() => Assert.Equal($"/weather/radar/images/frame{expectedFrame}", ShownFrame(tab)));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public async Task RadarStopsWhileOffScreenOrInAHiddenTabAndResumesWhenShown(bool visible, int expectedFrame)
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)), clock);
        var tab = Render(context);
        WaitForRadarPlayback(tab);
        var view = tab.FindComponent<WeatherRadarView>().Instance;

        await view.SetVisible(false);
        if (visible)
            await view.SetVisible(true);

        // Act
        clock.Advance(visible ? RadarLatestHold : RadarLatestHold * 3);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal($"/weather/radar/images/frame{expectedFrame}", ShownFrame(tab)));
    }

    [Fact]
    public async Task ASingleRadarFrameIsAnImageWithoutPlayback()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Radar = WeatherFakes.Radar(RadarFrameState.Precipitation) };
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);

        // Act
        clock.Advance(RadarLatestHold * 3);

        // Assert
        var radar = tab.Find("[aria-labelledby=weather-radar-title]");

        Assert.Empty(radar.QuerySelectorAll("button, time"));
        var map = radar.QuerySelector(".weather-radar__map")!;
        Assert.Equal(("img", "Precipitation radar around Portland, Oregon, United States"), (map.GetAttribute("role"), map.GetAttribute("aria-label")));
        Assert.Equal("/weather/radar/images/frame0", ShownFrame(tab));
    }

    private static string? ShownFrame(IRenderedComponent<WeatherTab> tab) =>
        tab.Find("[aria-labelledby=weather-radar-title]").QuerySelector(".weather-radar__frame:not([hidden])")?.GetAttribute("src");

    private static IElement Toggle(IRenderedComponent<WeatherTab> tab) => tab.Find("button.weather-radar__toggle");

    private static void WaitForRadarPlayback(IRenderedComponent<WeatherTab> tab) =>
        tab.WaitForState(() => Toggle(tab).GetAttribute("aria-label")!.StartsWith("Pause", StringComparison.Ordinal));

    private static void WaitForRadarFrame(IRenderedComponent<WeatherTab> tab, int frame) =>
        tab.WaitForState(() => ShownFrame(tab) == $"/weather/radar/images/frame{frame}");

    [Fact]
    public async Task AFailedRadarFrameShowsAnAccessibleUnavailableState()
    {
        // Arrange
        await using var context = CreateContext(new(new SavedWeatherPlace(Oregon, null, true)));
        var tab = Render(context);

        // Act
        await FailRadarFrame(tab);

        // Assert
        Assert.Empty(tab.FindAll(".weather-radar__frame:not([hidden])"));
        Assert.NotNull(tab.Find("[data-state=weather-radar-frame-unavailable]"));
        Assert.EndsWith(", frame unavailable", Toggle(tab).GetAttribute("aria-label"));
    }

    [Fact]
    public async Task AFailedRadarBaseMapShowsAnUnavailableState()
    {
        // Arrange
        await using var context = CreateContext(new(new SavedWeatherPlace(Oregon, null, true)));
        var tab = Render(context);

        // Act
        await FailRadarBaseMap(tab);

        // Assert
        Assert.NotNull(tab.Find("[data-state=weather-radar-no-base-map]"));
    }

    [Fact]
    public async Task RefreshingRadarRetriesTheSameImageUrlsAfterFailures()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        await FailRadarFrame(tab);
        await FailRadarBaseMap(tab);

        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Radar = WeatherFakes.Radar() };

        // Act
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));

        // Assert
        Assert.Equal("/weather/radar/images/frame2", tab.Find(".weather-radar__frame:not([hidden])").GetAttribute("src"));
        Assert.Equal("/weather/radar/images/base", tab.Find("img.weather-radar__layer:not(.weather-radar__frame)").GetAttribute("src"));
        Assert.Empty(tab.FindAll("[data-state=weather-radar-frame-unavailable], [data-state=weather-radar-no-base-map]"));
    }

    [Fact]
    public async Task SlowRadarDoesNotBlockWeather()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        var late = new TaskCompletionSource<RadarReport>();
        inputs.RadarOverride = (_, _) => late.Task;
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
        Assert.NotNull(tab.Find("[data-state=weather-radar-loading]"));
    }

    [Fact]
    public async Task RadarShowsTheFrameWhenASlowReadFinishes()
    {
        // Arrange
        var late = new TaskCompletionSource<RadarReport>();
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { RadarOverride = (_, _) => late.Task };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        // Act
        await tab.InvokeAsync(() => late.SetResult(WeatherFakes.Radar(RadarFrameState.Precipitation)));

        // Assert
        Assert.Single(tab.FindAll(".weather-radar__frame"));
    }

    [Fact]
    public async Task APlaceWithRadarButNoAlertCoverageSaysOnlyAlertsAreUnavailable()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Leeds, null, true));
        inputs.Latest[Leeds.Id] = PlaceReadings.None with
        {
            Alerts = AlertReport.NotCovered(Now), Radar = WeatherFakes.Radar(RadarFrameState.Precipitation),
        };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("Official alerts aren't available for this place.", tab.Find("[data-state=weather-alerts-no-coverage]").TextContent.Trim());
        Assert.Empty(tab.FindAll("[data-state=weather-no-coverage], [data-state=weather-radar-no-coverage]"));
        Assert.NotEmpty(tab.FindAll(".weather-radar__frame"));
    }

    [Fact]
    public async Task APlaceOutsideTheUsHasForecastButNoAlertOrRadarCoverage()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Leeds, null, true));
        inputs.Latest[Leeds.Id] = PlaceReadings.None with { Alerts = AlertReport.NotCovered(Now), Radar = RadarReport.NotCovered(Now) };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("Official alerts and radar aren't available for this place.", tab.Find("[data-state=weather-no-coverage]").TextContent.Trim());
        Assert.Empty(tab.FindAll("[data-state=weather-radar-no-coverage], [data-state=weather-alerts-no-coverage]"));
        Assert.Empty(tab.FindAll("[aria-labelledby=weather-radar-title], [aria-labelledby=weather-alerts-title], .weather-alerts-none"));
        Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
        Assert.Empty(inputs.AlertReads);
        Assert.Empty(inputs.RadarReads);
    }

    [Fact]
    public async Task AFailedRadarReadDoesNotBlockConditions()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            RadarOverride = (_, _) => Task.FromException<RadarReport>(new RadarUnavailableException()),
        };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("temporarily unavailable", tab.Find("[data-state=weather-radar-unavailable]").TextContent);
        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RadarRefreshDisplaysOrKeepsTheLastFrames(bool failed)
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            RadarOverride = (_, _) => Task.FromException<RadarReport>(new RadarUnavailableException()),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        inputs.Latest[Oregon.Id] = PlaceReadings.None with
        {
            Radar = WeatherFakes.Radar(RadarFrameState.Precipitation, RadarFrameState.Unavailable),
        };
        if (failed)
        {
            SetJobs(tab, Job("first", WorkItemStatus.Completed));
            inputs.Latest[Oregon.Id] = inputs.Latest[Oregon.Id] with { RadarFailed = true };
        }

        // Act
        SetJobs(tab, Job("second", WorkItemStatus.Completed));

        // Assert
        Assert.Equal(failed, tab.FindAll("[data-state=weather-radar-refresh-failed]").Count != 0);
        Assert.NotNull(tab.Find("button.weather-radar__toggle"));
        Assert.NotNull(tab.Find("[aria-labelledby=weather-radar-title] [data-state=weather-radar-frame-unavailable]"));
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
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("minor", AlertSeverity.Minor, Now.AddHours(1))),
        };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("Active alert for Portland, Oregon", tab.Find("#weather-alerts-title").TextContent);
        Assert.Equal("Minor", tab.Find("li.weather-alerts__alert").GetAttribute("data-severity"));
    }

    [Fact]
    public async Task NoActiveAlertsShowsAnAllClear()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("No active alerts for Portland, Oregon", tab.Find(".weather-alerts-none").TextContent);
        Assert.Empty(tab.FindAll(".weather-tabs__alert"));
    }

    [Fact]
    public async Task PendingAlertsDoNotBlockConditionsForecastOrRadar()
    {
        // Arrange
        var pending = new TaskCompletionSource<AlertReport>();
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { AlertsOverride = (_, _) => pending.Task };
        await using var context = CreateContext(inputs);

        // Act
        var tab = Render(context);

        // Assert
        Assert.NotNull(tab.Find("[data-state=weather-alerts-loading]"));
        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
        Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-radar-title]"));
    }

    [Fact]
    public async Task AFailedAlertReadIsNotAnAllClear()
    {
        // Arrange
        var pending = new TaskCompletionSource<AlertReport>();
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { AlertsOverride = (_, _) => pending.Task };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        // Act
        await tab.InvokeAsync(() => pending.SetException(new AlertsUnavailableException()));

        // Assert
        Assert.Contains("temporarily unavailable", tab.Find("[data-state=weather-alerts-unavailable]").TextContent);
        Assert.Empty(tab.FindAll(".weather-alerts-none"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefreshShowsActiveAlertsAfterAnAlertReadFailed(bool refreshFailed)
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            AlertsOverride = (_, _) => Task.FromException<AlertReport>(new AlertsUnavailableException()),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        inputs.Latest[Oregon.Id] = PlaceReadings.None with
        {
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("a", AlertSeverity.Severe, Now.AddHours(1))),
        };
        if (refreshFailed)
        {
            SetJobs(tab, Job("first", WorkItemStatus.Completed));
            inputs.Latest[Oregon.Id] = inputs.Latest[Oregon.Id] with { AlertsFailed = true };
        }

        // Act
        SetJobs(tab, Job("second", WorkItemStatus.Completed));

        // Assert
        Assert.Equal(refreshFailed, tab.FindAll("[data-state=weather-alerts-refresh-failed]").Count != 0);
        Assert.Single(tab.FindAll("li.weather-alerts__alert"));
    }

    [Fact]
    public async Task AFailedAlertRefreshWithNoActiveAlertsIsNotAnAllClear()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        inputs.Latest[Oregon.Id] = PlaceReadings.None with { Alerts = WeatherFakes.Alerts(), AlertsFailed = true };

        // Act
        var hadAllClear = tab.FindAll(".weather-alerts-none").Count != 0;
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));

        // Assert
        Assert.True(hadAllClear);
        Assert.Contains("temporarily unavailable", tab.Find("[data-state=weather-alerts-unavailable]").TextContent);
        Assert.Empty(tab.FindAll(".weather-alerts-none, [aria-labelledby=weather-alerts-title]"));
    }

    [Fact]
    public async Task AnUnconfiguredWeatherCompanionIsShownOnceAsAChoiceNotAFailure()
    {
        // Arrange
        await using var context = CreateContext(InputsWithDisabledWeatherCompanion());

        // Act
        var tab = Render(context);

        // Assert
        var notice = tab.Find("[data-state=weather-alerts-disabled]");
        Assert.Contains("Add NOAA / National Weather Service in Weather places to get weather alerts and radar.",
            notice.TextContent);
        Assert.Equal("./connections/weather", notice.QuerySelector("a")!.GetAttribute("href"));
        Assert.DoesNotContain("temporarily unavailable", tab.Markup);
        Assert.DoesNotContain("Try Refresh", tab.Markup);
        Assert.Empty(tab.FindAll("[data-state=weather-radar-disabled], [data-state=weather-refresh-failed]"));
        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
    }

    [Fact]
    public async Task ACompletedRefreshDoesNotRereadADisabledProvider()
    {
        // Arrange
        var inputs = InputsWithDisabledWeatherCompanion();
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        // Act
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));

        // Assert
        Assert.Equal([Oregon.Id], inputs.AlertReads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingTheWeatherCompanionSettingRechecksItsReadings(bool enabled)
    {
        // Arrange
        var inputs = enabled ? InputsWithDisabledWeatherCompanion() : new(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        inputs.AlertsOverride = enabled ? null : (_, _) => Task.FromException<AlertReport>(new ProviderDisabledException("NOAA / National Weather Service"));
        inputs.RadarOverride = null;

        // Act
        await ReloadAsync(tab, context, IUserProviders.Changed);

        // Assert
        if (enabled)
        {
            tab.WaitForAssertion(() => Assert.NotNull(tab.Find(".weather-alerts-none")));
            Assert.Empty(tab.FindAll("[data-state=weather-alerts-disabled]"));
            Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-radar-title]"));
        }
        else
        {
            tab.WaitForAssertion(() => Assert.NotNull(tab.Find("[data-state=weather-alerts-disabled]")));
            Assert.Empty(tab.FindAll(".weather-alerts-none"));
        }
    }

    [Fact]
    public async Task ARefreshThatFindsAlertsTurnedOffReplacesCachedAlerts()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("a", AlertSeverity.Severe, Now.AddHours(1))),
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        tab.WaitForState(() => tab.FindAll("li.weather-alerts__alert").Count == 1);

        inputs.Latest[Oregon.Id] = PlaceReadings.None with { AlertsDisabled = "NOAA / National Weather Service" };

        // Act
        var activeAlertsBeforeRefresh = tab.FindAll("li.weather-alerts__alert").Count;
        SetJobs(tab, Job("refresh", WorkItemStatus.Completed));

        // Assert
        Assert.Equal(1, activeAlertsBeforeRefresh);
        Assert.NotNull(tab.Find("[data-state=weather-alerts-disabled]"));
        Assert.Empty(tab.FindAll("li.weather-alerts__alert, [data-state=weather-alerts-unavailable]"));
    }

    [Fact]
    public async Task ALinkedPlaceTakesPrecedenceOverTheRememberedAndDefaultPlaces()
    {
        // Arrange
        var inputs = LinkedPlaces();
        await using var context = CreateContext(inputs);
        context.JSInterop.Setup<string?>("localStorage.getItem", LastViewedKey).SetResult(Leeds.Id.ToString());

        // Act
        var shell = new RoutedWeather(context, WeatherPaneView.Place(Maine.Id));

        // Assert
        Assert.Equal("Portland", SelectedTab(shell.Tab));
        Assert.Equal([Maine.Id], inputs.Reads);
    }

    [Theory]
    [InlineData("Leeds", "./weather/places/3")]
    [InlineData("Overview", "./weather")]
    public async Task SelectingAWeatherTabRequestsItsLink(string name, string href)
    {
        // Arrange
        await using var context = CreateContext(LinkedPlaces());
        var shell = new RoutedWeather(context, WeatherPaneView.Place(Maine.Id));

        // Act
        await SelectTab(shell.Tab, name);

        // Assert
        var destination = Assert.Single(shell.Navigations);
        Assert.Equal(name == "Overview" ? new PaneDestination(WeatherPaneView.PaneId) : WeatherPaneView.Place(Leeds.Id), destination);
        Assert.Equal(href, new PaneRoutes([new WeatherPaneView()]).Href(destination));
        Assert.Equal(name, SelectedTab(shell.Tab));
    }

    [Theory]
    [InlineData(null, "2", "Portland")]
    [InlineData("3", null, "Home")]
    [InlineData(null, "3", "Leeds")]
    public async Task WeatherHistoryRestoresTheDestinationPlace(string? startId, string? destinationId, string selected)
    {
        // Arrange
        await using var context = CreateContext(LinkedPlaces());
        var shell = new RoutedWeather(context, new(WeatherPaneView.PaneId, ItemId: startId));

        // Act
        shell.Go(new(WeatherPaneView.PaneId, ItemId: destinationId));

        // Assert
        Assert.Equal(selected, SelectedTab(shell.Tab));
    }

    [Fact]
    public async Task AnExistingPlaceLinkStillOpensThePlaceAfterARename()
    {
        // Arrange
        var inputs = LinkedPlaces();
        await using var context = CreateContext(inputs);
        var link = WeatherPaneView.Place(Leeds.Id);
        var shell = new RoutedWeather(context, link);
        await inputs.RenameAsync(Leeds.Id, "Work", default);
        await ReloadAsync(shell.Tab, context, WeatherPaneView.SavedPlacesChanged);
        shell.Go(new(WeatherPaneView.PaneId));

        // Act
        shell.Go(link);

        // Assert
        Assert.Equal("Work", SelectedTab(shell.Tab));
    }

    [Fact]
    public async Task FollowingAnExplicitOverviewLinkKeepsTheOverviewSelected()
    {
        // Arrange
        await using var context = CreateContext(LinkedPlaces());
        var shell = new RoutedWeather(context, WeatherPaneView.Place(Leeds.Id));
        await SelectTab(shell.Tab, "Overview");

        // Act
        shell.Go(shell.Navigations[^1]);

        // Assert
        Assert.Equal("Overview", SelectedTab(shell.Tab));
        Assert.NotNull(shell.Tab.Find(".weather-overview__place"));
    }

    [Theory]
    [InlineData("999")]
    [InlineData("03")]
    [InlineData("not-a-place")]
    public async Task UnknownPlaceLinksShowTheUnavailableStateWithoutReadsOrWrites(string placeId)
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Leeds, null, false));
        await using var context = CreateContext(inputs);

        // Act
        var shell = new RoutedWeather(context, new(WeatherPaneView.PaneId, ItemId: placeId));

        // Assert
        var state = shell.Tab.Find("[data-state=weather-place-unavailable]");
        Assert.Contains("This place isn't available.", state.TextContent);
        Assert.Null(SelectedTab(shell.Tab));
        Assert.Empty(inputs.Reads);
        Assert.Empty(shell.Tab.FindAll("[aria-labelledby=weather-manage-title], [aria-labelledby=weather-conditions-title], .weather-overview__place"));
        Assert.Equal(2, inputs.Places.Count);
    }

    [Theory]
    [InlineData("999", false)]
    [InlineData("03", false)]
    [InlineData("not-a-place", false)]
    [InlineData("3", true)]
    public async Task BackToWeatherRequestsTheRootRouteFromAnUnavailablePlace(string placeId, bool removed)
    {
        // Arrange
        var inputs = LinkedPlaces();
        await using var context = CreateContext(inputs);
        var shell = await ShowUnavailablePlace(context, inputs, placeId, removed);

        // Act
        await Button(shell.Tab, "Back to Weather");

        // Assert
        Assert.Equal(new PaneDestination(WeatherPaneView.PaneId), Assert.Single(shell.Navigations));
    }

    [Theory]
    [InlineData("999", false)]
    [InlineData("03", false)]
    [InlineData("not-a-place", false)]
    [InlineData("3", true)]
    public async Task FollowingTheRootRouteFromAnUnavailablePlaceRestoresTheDefault(string placeId, bool removed)
    {
        // Arrange
        var inputs = LinkedPlaces();
        await using var context = CreateContext(inputs);
        var shell = await ShowUnavailablePlace(context, inputs, placeId, removed);
        await Button(shell.Tab, "Back to Weather");

        // Act
        shell.Go(shell.Navigations[^1]);

        // Assert
        Assert.Equal("Home", SelectedTab(shell.Tab));
        Assert.Empty(shell.Tab.FindAll("[data-state=weather-place-unavailable]"));
    }

    [Fact]
    public async Task APlaceLinkIsNotUnavailableWhileSavedPlacesLoad()
    {
        // Arrange
        var inputs = LinkedPlaces();
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inputs.ListGate = () => listed.Task;
        await using var context = CreateContext(inputs);

        // Act
        var shell = new RoutedWeather(context, WeatherPaneView.Place(Maine.Id));

        // Assert
        Assert.Empty(shell.Tab.FindAll("[data-state=weather-place-unavailable]"));
    }

    [Fact]
    public async Task APlaceLinkSelectsItsPlaceWhenSavedPlacesFinishLoading()
    {
        // Arrange
        var (inputs, _) = CreatePendingLinkedRead();
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inputs.ListGate = () => listed.Task;
        await using var context = CreateContext(inputs);
        var shell = new RoutedWeather(context, WeatherPaneView.Place(Maine.Id));

        // Act
        await shell.Tab.InvokeAsync(listed.SetResult);

        // Assert
        shell.Tab.WaitForAssertion(() => Assert.Equal("Portland", SelectedTab(shell.Tab)));
        Assert.NotNull(shell.Tab.Find("[data-state=weather-loading]"));
    }

    [Fact]
    public async Task AReadForAnOlderLinkDoesNotReplaceTheNewerLinksWeather()
    {
        // Arrange
        var (inputs, maine) = CreatePendingLinkedRead();
        await using var context = CreateContext(inputs);
        var shell = new RoutedWeather(context, WeatherPaneView.Place(Maine.Id));
        shell.Tab.WaitForState(() => shell.Tab.FindAll("[data-state=weather-loading]").Count == 1);
        shell.Go(WeatherPaneView.Place(Leeds.Id));
        var renders = shell.Tab.RenderCount;

        // Act
        await shell.Tab.InvokeAsync(() => maine.SetResult(WeatherFakes.Report(Estimate with { Temperature = 40 })));

        // Assert
        shell.Tab.WaitForState(() => shell.Tab.RenderCount > renders);
        Assert.Equal("Leeds", SelectedTab(shell.Tab));
        Assert.Equal("3 °C", shell.Tab.Find("[aria-labelledby=weather-conditions-title] dd").TextContent);
    }

    private static (WeatherInputsFake Inputs, TaskCompletionSource<WeatherReport> Maine) CreatePendingLinkedRead()
    {
        var maine = new TaskCompletionSource<WeatherReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = LinkedPlaces();
        inputs.ReadOverride = location => location.Id == Maine.Id ? maine.Task
            : Task.FromResult(WeatherFakes.Report(Estimate with { Temperature = location.Id }));
        return (inputs, maine);
    }

    [Fact]
    public async Task RemovingAPlaceMakesItsExistingLinkUnavailable()
    {
        // Arrange
        var inputs = LinkedPlaces();
        await using var context = CreateContext(inputs);
        var shell = new RoutedWeather(context, WeatherPaneView.Place(Leeds.Id));
        await inputs.RemoveAsync(Leeds.Id, default);

        // Act
        await ReloadAsync(shell.Tab, context, WeatherPaneView.SavedPlacesChanged);

        // Assert
        Assert.NotNull(shell.Tab.Find("[data-state=weather-place-unavailable]"));
    }

    [Fact]
    public async Task RemovingAPlaceFromSettingsDoesNotOverrideANewerLink()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Leeds, null, false));
        await using var context = CreateContext(inputs);
        var shell = new RoutedSettings(context, new PaneDestination(ConnectionRoutes.PaneId, "weather", ItemId: Leeds.Id.ToString()));
        var reload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inputs.ListGate = () => reload.Task;
        await Button(shell.Tab, "Remove place");
        var remove = Button(shell.Tab, "Confirm removal");
        shell.Go(new PaneDestination(ConnectionRoutes.PaneId, "weather", ItemId: Oregon.Id.ToString()));

        // Act
        await shell.Tab.InvokeAsync(reload.SetResult);

        // Assert
        await remove;
        Assert.Empty(shell.Navigations);
        Assert.Equal("Home", shell.Tab.Find("#weather-place-label").GetAttribute("value"));
        Assert.Equal(Oregon.Id, Assert.Single(inputs.Places).Location.Id);
    }

    private static WorkItemProgress Job(string id, WorkItemStatus status, string message = "") =>
        new(id, WeatherPaneView.RefreshSource, WeatherPaneView.RefreshTitle, status, 0, message, Now, [], [], WeatherPaneView.RefreshKind);

    private static IRenderedComponent<WeatherTab> RenderWithQueuedRefresh(BunitContext context) =>
        context.Render<WeatherTab>(p => p.Add(component => component.Context,
            new([Job("refresh", WorkItemStatus.Queued)], null, default, default, OwnerId: OwnerId)));

    private static WeatherInputsFake DateLinePlaces() => new(
        new(Oregon with { Longitude = -179.8, Latitude = 10 }, "West", false),
        new(Maine with { Longitude = 179.8, Latitude = 10.1 }, "East", false),
        new(Leeds with { Longitude = 179.6, Latitude = 10.2 }, "Third", false));

    private static PlaceReadings OverviewReadings() => PlaceReadings.None with
    {
        Weather = WeatherFakes.Report(Estimate with { Temperature = 0 }),
        Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("old", AlertSeverity.Extreme, Now.AddMinutes(-1)),
            WeatherFakes.Alert("current", AlertSeverity.Severe, Now.AddMinutes(1)),
            WeatherFakes.Alert("minor", AlertSeverity.Minor, Now.AddHours(1))),
    };

    private static string OverviewPinLabel(IRenderedComponent<WeatherTab> tab, string place) =>
        tab.FindAll(".weather-overview__pin").Select(pin => pin.GetAttribute("aria-label")!)
            .Single(label => label.StartsWith(place, StringComparison.Ordinal));

    private static Task FailRadarFrame(IRenderedComponent<WeatherTab> tab) =>
        tab.Find(".weather-radar__frame:not([hidden])").TriggerEventAsync("onerror", EventArgs.Empty);

    private static Task FailRadarBaseMap(IRenderedComponent<WeatherTab> tab) =>
        tab.Find("img.weather-radar__layer:not(.weather-radar__frame)").TriggerEventAsync("onerror", EventArgs.Empty);

    private static WeatherInputsFake InputsWithDisabledWeatherCompanion() => new(new SavedWeatherPlace(Oregon, null, true))
    {
        AlertsOverride = (_, _) => Task.FromException<AlertReport>(new ProviderDisabledException("NOAA / National Weather Service")),
        RadarOverride = (_, _) => Task.FromException<RadarReport>(new ProviderDisabledException("NOAA / National Weather Service")),
    };

    private static WeatherInputsFake LinkedPlaces() => new(new(Oregon, "Home", true), new(Maine, null, false), new(Leeds, null, false));

    private static async Task<RoutedWeather> ShowUnavailablePlace(BunitContext context, WeatherInputsFake inputs, string placeId, bool removed)
    {
        var shell = new RoutedWeather(context, new(WeatherPaneView.PaneId, ItemId: placeId));
        if (removed)
        {
            await inputs.RemoveAsync(long.Parse(placeId, CultureInfo.InvariantCulture), default);
            await ReloadAsync(shell.Tab, context, WeatherPaneView.SavedPlacesChanged);
        }
        return shell;
    }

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
