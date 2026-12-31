using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using TayOs.Services;
using Xunit;
using WeatherCondition = TayOs.Weather.WeatherCondition;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherTodayCardTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();

    [Fact]
    public async Task SummarizesTheDefaultPlaceInTheSavedUnitAndLinksToWeather()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new(WeatherFakes.Maine, null, false), new(WeatherFakes.Oregon, "Home", true))
        {
            Unit = TemperatureUnit.Fahrenheit,
        };
        await using var context = CreateContext(inputs);

        // Act
        var card = Render(context);

        // Assert
        Assert.Equal([WeatherFakes.Oregon.Id], inputs.Reads);
        Assert.Contains("Home", card.Find(".weather-today__place").TextContent);
        Assert.Contains("50 °F", card.Find(".weather-today__now").TextContent);
        Assert.Equal(["54 °F", "39 °F", "60 %"], card.FindAll(".weather-today__facts dd").Select(dd => dd.TextContent));
        Assert.Contains("Updated 08:00 place time", card.Find(".weather-today__updated").TextContent.Trim());
        Assert.DoesNotContain("Stale", card.Markup);
        Assert.DoesNotContain("model estimate", card.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Open-Meteo", card.Markup);
        Assert.DoesNotContain("CC BY", card.Markup);
        Assert.Empty(card.FindAll("button"));
        var link = Assert.Single(card.FindAll("a"));
        Assert.Equal("Weather", link.TextContent);
        Assert.Equal("./weather", link.GetAttribute("href"));
    }

    [Fact]
    public async Task LeadsWithTheSkyAndTemperatureAndShowsTheNextHoursFromTheCurrentOne()
    {
        // Arrange
        var inputs = InputsWithUpcomingHours();
        var clock = new FakeTimeProvider(WeatherFakes.Now.AddMinutes(30));
        await using var context = CreateContext(inputs, clock: clock);

        // Act
        var card = Render(context);

        // Assert
        var now = card.Find(".weather-today__now");
        Assert.Equal("Snow", now.QuerySelector(".weather-condition > span")!.TextContent);
        Assert.NotNull(now.QuerySelector(".weather-condition > svg[aria-hidden=true]"));
        Assert.Equal("Temperature 10 °C", now.QuerySelector(".weather-today__temperature")!.TextContent);
        Assert.Equal(["12 °C", "4 °C", "60 %"], card.FindAll(".weather-today__facts dd").Select(dd => dd.TextContent));

        var region = card.Find(".weather-hourly--compact[role=region]");
        Assert.Equal("weather-today-hours-title", region.GetAttribute("aria-labelledby"));
        Assert.Equal("Next hours", card.Find("#weather-today-hours-title").TextContent);
        Assert.Empty(card.FindAll(".weather-hourly__wind"));
        var cells = HourCells(card);
        Assert.Equal(WeatherTodayCard.HourCount, cells.Length);
        Assert.Equal(["08:00", "Mostly clear", "Temperature 10 °C", "Precipitation chance 10 %"], cells[0]);
        Assert.Equal(["15:00", "Freezing rain", "Temperature 17 °C", "Precipitation chance 45 %"], cells[^1]);
        Assert.Equal("time", card.Find(".weather-hourly__hour").GetAttribute("aria-current"));
        Assert.Equal("Now", Assert.Single(card.FindAll(".weather-hourly__now")).TextContent);
    }

    [Fact]
    public async Task TheHourlyStripMovesWithTheClockWithoutAnotherProviderRequest()
    {
        // Arrange
        var inputs = InputsWithUpcomingHours();
        var clock = new FakeTimeProvider(WeatherFakes.Now.AddMinutes(30));
        await using var context = CreateContext(inputs, clock: clock);
        var card = Render(context);

        // Act
        clock.Advance(TimeSpan.FromHours(1));

        // Assert
        card.WaitForAssertion(() => Assert.Equal("09:00", HourCells(card)[0][0]));
        Assert.Single(inputs.Reads);
    }

    [Fact]
    public async Task MissingConditionsAndValuesSayTheyAreUnavailable()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true));
        await using var context = CreateContext(inputs);

        // Act
        var card = Render(context);

        // Assert
        Assert.Equal("Condition unavailable", card.Find(".weather-today__now .weather-condition > span").TextContent);
        Assert.Equal([["08:00", "Condition unavailable", "Temperature 10 °C", "Precipitation chance 40 %"],
            ["09:00", "Condition unavailable", "Temperature Unavailable", "Precipitation chance 45 %"]], HourCells(card));
    }

    [Fact]
    public async Task AForecastWithoutUpcomingHoursSaysTheHourlyForecastIsUnavailable()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true))
        {
            Report = WeatherFakes.Report(forecast: WeatherFakes.Forecast with { Hours = [new(WeatherFakes.Now.AddHours(-2), 3, 5, 1, 2)] }),
        };
        await using var context = CreateContext(inputs);

        // Act
        var card = Render(context);

        // Assert
        Assert.Equal("The hourly forecast is unavailable.", card.Find("[data-state=weather-hourly-unavailable]").TextContent);
        Assert.Contains("10 °C", card.Find(".weather-today__now").TextContent);
    }

    [Fact]
    public async Task RendersNothingWithoutASavedPlace()
    {
        // Arrange
        var inputs = new WeatherInputsFake();
        await using var context = CreateContext(inputs);

        // Act
        var card = Render(context);

        // Assert
        Assert.Empty(card.Markup.Trim());
        Assert.Empty(inputs.Reads);
    }

    [Fact]
    public async Task NeverChoosesADefaultOnTheUsersBehalf()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, false));
        await using var context = CreateContext(inputs);

        // Act
        var card = Render(context);

        // Assert
        Assert.Contains("No default place is set", card.Find("[data-state=weather-today-no-default]").TextContent);
        Assert.Equal("Choose a default place", card.Find("a[href='./connections/weather']").TextContent.Trim());
        Assert.Empty(inputs.Reads);
        Assert.Empty(card.FindAll(".weather-today__place"));
        Assert.Empty(card.FindAll(".weather-hourly"));
    }

    [Fact]
    public async Task AQueuedRefreshShowsLoadingWithoutReadingTheProvider()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true));
        await using var context = CreateContext(inputs);
        var view = ViewWithQueuedRefresh();

        // Act
        var card = Render(context, view);

        // Assert
        Assert.Contains("Loading forecast", card.Find("[data-state=weather-today-forecast-loading]").TextContent);
        Assert.Empty(inputs.Reads);
    }

    [Theory]
    [InlineData(WorkItemStatus.Completed)]
    [InlineData(WorkItemStatus.Failed)]
    public async Task ARefreshOnAnotherReplicaLoadsAnEmptyLocalCacheOnlyAfterSuccess(WorkItemStatus status)
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true));
        await using var context = CreateContext(inputs);
        var view = ViewWithQueuedRefresh();
        var card = Render(context, view);
        var terminalView = view with { WorkItems = [view.WorkItems.Single() with { Status = status }] };

        // Act
        card.Render(p => p.Add(component => component.Context, terminalView));

        // Assert
        Assert.Empty(card.FindAll("[data-state=weather-today-forecast-loading]"));
        if (status == WorkItemStatus.Completed)
        {
            Assert.Equal(WeatherFakes.Oregon.Id, Assert.Single(inputs.Reads));
            Assert.NotNull(card.Find(".weather-today__temperature"));
        }
        else
        {
            Assert.Empty(inputs.Reads);
            Assert.Equal("Forecast not loaded yet", card.Find("[data-state=weather-today-forecast-not-loaded]").TextContent);
            Assert.Equal("Refresh", card.Find("button").TextContent.Trim());
        }
    }

    [Theory]
    [InlineData(true, null, "50 °F")]
    [InlineData(false, null, "10 °C")]
    [InlineData(true, TemperatureUnit.Celsius, "10 °C")]
    public async Task TheTodayCardUsesTheSavedChoiceOrTheBrowserDefault(bool customaryUnits, TemperatureUnit? choice, string temperature)
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true)) { Unit = choice };
        await using var context = CreateContext(inputs, customaryUnits: customaryUnits);

        // Act
        var card = Render(context);

        // Assert
        card.WaitForAssertion(() => Assert.Contains(temperature, card.Find(".weather-today__now").TextContent));
    }

    [Fact]
    public async Task ReloadsOnPreferenceChangesWithoutAnotherProviderRequest()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true));
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(inputs, changes);
        var card = Render(context);
        inputs.Unit = TemperatureUnit.Fahrenheit;

        // Act
        var beforePreferenceChange = card.Find(".weather-today__now").TextContent;
        changes.Publish(OwnerId, WeatherPaneView.PreferencesChanged);

        // Assert
        Assert.Contains("10 °C", beforePreferenceChange);
        card.WaitForAssertion(() => Assert.Contains("50 °F", card.Find(".weather-today__now").TextContent));
        Assert.Single(inputs.Reads);
    }

    [Fact]
    public async Task MarksAnOldSummaryStaleAndShowsThatNoForecastIsAvailableForToday()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true));
        await using var context = CreateContext(inputs, clock: new FakeTimeProvider(WeatherFakes.Now.AddDays(2)));

        // Act
        var card = Render(context);

        // Assert
        Assert.Contains("Stale", card.Find(".weather-today__updated").TextContent);
        Assert.Contains("Today's forecast is unavailable", card.Find("[data-state=weather-today-no-forecast]").TextContent);
    }

    [Theory]
    [InlineData(15, false)]
    [InlineData(60, true)]
    public async Task TheEstimateAgesBeforeTheRetrievalWhileTodayStaysOpenWithoutRefetching(int minutesElapsed, bool retrievalIsStale)
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true));
        var clock = new FakeTimeProvider(WeatherFakes.Now);
        await using var context = CreateContext(inputs, clock: clock);
        var card = Render(context);

        // The estimate is 45 minutes old when loaded, so it ages first; the retrieval follows an hour after loading.
        // Act
        var beforeAging = card.Markup;
        clock.Advance(TimeSpan.FromMinutes(minutesElapsed));

        // Assert
        Assert.DoesNotContain("Stale", beforeAging);
        card.WaitForAssertion(() => Assert.Equal("Stale", card.Find(".weather-today__now .status-chip").TextContent));
        Assert.Equal(retrievalIsStale, card.Find(".weather-today__updated").TextContent.Contains("Stale", StringComparison.Ordinal));
        Assert.Equal("12 °C", card.FindAll(".weather-today__facts dd")[0].TextContent);
        Assert.Single(inputs.Reads);
    }

    [Fact]
    public async Task TheSummaryShowsTheNextDaysForecastAfterLocalMidnightWithoutRefetching()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true));
        var clock = new FakeTimeProvider(WeatherFakes.Now);
        await using var context = CreateContext(inputs, clock: clock);
        var card = Render(context);

        // Act
        clock.Advance(TimeSpan.FromHours(16));

        // Assert
        // Past midnight in Portland, the fake forecast's next day has no low or precipitation chance.
        card.WaitForAssertion(() =>
            Assert.Equal(["9 °C", "Unavailable", "Unavailable"], card.FindAll(".weather-today__facts dd").Select(dd => dd.TextContent)));
        Assert.Single(inputs.Reads);
    }

    [Fact]
    public async Task ShowsOnlyTheDefaultPlacesActiveAlertsAlongsideTheForecast()
    {
        // Arrange
        var inputs = InputsWithActiveAndExpiredAlerts();
        await using var context = CreateContext(inputs);

        // Act
        var card = Render(context);

        // Assert
        var alert = Assert.Single(card.FindAll(".weather-today__alert"));
        Assert.Equal("Minor", alert.GetAttribute("data-severity"));
        Assert.Equal("Minor Test Warning until Tue 10:00", alert.TextContent.Trim());
        Assert.Equal(2, card.FindAll(".weather-hourly__hour").Count);
    }

    [Fact]
    public async Task ARefreshReplacesTheSummaryWithItsLatestReadingsWithoutAnotherProviderRequest()
    {
        // Arrange
        var inputs = InputsWithActiveAndExpiredAlerts();
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(inputs, changes);
        var card = Render(context);
        inputs.Latest[WeatherFakes.Oregon.Id] = PlaceReadings.None with
        {
            Weather = WeatherFakes.Report(WeatherFakes.Estimate with { Temperature = 2 }),
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("extreme", AlertSeverity.Extreme, WeatherFakes.Now.AddHours(1))),
        };

        // Act
        changes.Publish(OwnerId, WeatherPaneView.ReadingsChanged);

        // Assert
        card.WaitForAssertion(() => Assert.Equal("Extreme", card.Find(".weather-today__alert").GetAttribute("data-severity")));
        Assert.Contains("2 °C", card.Find(".weather-today__now").TextContent);
        Assert.Equal([WeatherFakes.Oregon.Id], inputs.Reads);
        Assert.Equal([WeatherFakes.Oregon.Id], inputs.AlertReads);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(AlertSeverity.Severe)]
    public async Task AnUnavailableForecastIsReportedAndDoesNotHideActiveAlerts(AlertSeverity? severity)
    {
        // Arrange
        var inputs = InputsWithAnUnavailableForecast(severity);
        await using var context = CreateContext(inputs);

        // Act
        var card = Render(context);

        // Assert
        Assert.Contains("temporarily unavailable", card.Find("[data-state=weather-today-unavailable]").TextContent);
        Assert.Empty(card.FindAll(".weather-hourly"));
        if (severity is { } expected)
            Assert.Equal(expected.ToString(), card.Find(".weather-today__alert").GetAttribute("data-severity"));
        else
            Assert.Empty(card.FindAll(".weather-today__alert"));
    }

    [Fact]
    public async Task FailedRefreshReadsAreNotRetriedOnAnotherNotification()
    {
        // Arrange
        var inputs = InputsWithAnUnavailableForecast(AlertSeverity.Severe);
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(inputs, changes);
        var card = Render(context);
        inputs.Latest[WeatherFakes.Oregon.Id] = PlaceReadings.None with { WeatherFailed = true, AlertsFailed = true };
        await card.InvokeAsync(() => changes.Publish(OwnerId, WeatherPaneView.ReadingsChanged));
        var renderCount = card.RenderCount;

        // Act
        await card.InvokeAsync(() => changes.Publish(OwnerId, WeatherPaneView.ReadingsChanged));

        // Assert
        card.WaitForState(() => card.RenderCount > renderCount);
        Assert.NotNull(card.Find("[data-state=weather-today-unavailable]"));
        Assert.Single(inputs.Reads);
        Assert.Single(inputs.AlertReads);
        Assert.Equal("Severe", card.Find(".weather-today__alert").GetAttribute("data-severity"));
    }

    [Fact]
    public async Task UnavailableAlertsDontHideTheForecast()
    {
        // Arrange
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(WeatherFakes.Oregon, null, true))
        {
            AlertsOverride = (_, _) => Task.FromException<AlertReport>(new AlertsUnavailableException()),
        };
        await using var context = CreateContext(inputs);

        // Act
        var card = Render(context);

        // Assert
        Assert.Contains("10 °C", card.Find(".weather-today__now").TextContent);
        Assert.Empty(card.FindAll(".weather-today__alerts"));
    }

    private static WeatherInputsFake InputsWithUpcomingHours()
    {
        var skies = Enum.GetValues<WeatherCondition>();
        var hours = Enumerable.Range(-2, 14).Select(offset => new HourlyForecast(WeatherFakes.Now.AddHours(offset), 10 + offset, 5 * (offset + 2), 8, 20)
        {
            Condition = skies[(offset + 2) % skies.Length], IsDay = true,
        }).Reverse().ToArray();
        return new(new SavedWeatherPlace(WeatherFakes.Oregon, null, true))
        {
            Report = WeatherFakes.Report(WeatherFakes.Estimate with { Condition = WeatherCondition.Snow, IsDay = true },
                WeatherFakes.Forecast with { Hours = hours }),
        };
    }

    private static WeatherInputsFake InputsWithActiveAndExpiredAlerts() =>
        new(new(WeatherFakes.Maine, null, false), new(WeatherFakes.Oregon, null, true))
        {
            Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("expired", AlertSeverity.Severe, WeatherFakes.Now.AddMinutes(-1)),
                WeatherFakes.Alert("minor", AlertSeverity.Minor, WeatherFakes.Now.AddHours(2))),
        };

    private static WeatherInputsFake InputsWithAnUnavailableForecast(AlertSeverity? severity) =>
        new(new SavedWeatherPlace(WeatherFakes.Oregon, null, true))
        {
            ReadOverride = _ => Task.FromException<WeatherReport>(new WeatherUnavailableException()),
            Alerts = severity is { } active
                ? WeatherFakes.Alerts(WeatherFakes.Alert("active", active, WeatherFakes.Now.AddHours(2)))
                : WeatherFakes.Alerts(),
        };

    private static PaneViewContext ViewWithQueuedRefresh()
    {
        var job = new WorkItemProgress("refresh", "Weather", "Refresh weather", WorkItemStatus.Queued, 0, "",
            WeatherFakes.Now, [], [], WeatherPaneView.RefreshKind);
        return new([job], null, default, default, OwnerId: OwnerId);
    }

    /// <summary>Each hour of the card's strip as its time, condition, temperature and precipitation chance.</summary>
    private static string[][] HourCells(IRenderedComponent<WeatherTodayCard> card) => card.FindAll(".weather-hourly__hour").Select(cell => new[]
    {
        cell.QuerySelector(".weather-hourly__time")!.TextContent,
        cell.QuerySelector(".weather-condition > span")!.TextContent,
        cell.QuerySelector(".weather-hourly__temperature")!.TextContent,
        cell.QuerySelector(".weather-hourly__precipitation > span:last-child")!.TextContent,
    }).ToArray();

    private static IRenderedComponent<WeatherTodayCard> Render(BunitContext context, PaneViewContext? view = null) =>
        context.Render<WeatherTodayCard>(parameters => parameters
            .Add(card => card.Context, view ?? new PaneViewContext([], null, default, default, OwnerId: OwnerId)));

    private static BunitContext CreateContext(WeatherInputsFake inputs, FakeOwnerChanges? changes = null, FakeTimeProvider? clock = null,
        bool? customaryUnits = null)
    {
        var context = new BunitContext();
        context.Services.AddLogging().AddSingleton<IWeatherPaneInputs>(inputs)
            .AddSingleton<IBrowserLocalePreferences>(new FakeBrowserLocalePreferences(customaryUnits))
            .AddSingleton<TimeProvider>(clock ?? new(WeatherFakes.Now)).AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton<IOwnerChanges>(changes ?? new FakeOwnerChanges(OwnerId))
            .AddSingleton(new PaneRoutes([new WeatherPaneView(), new TayOs.Components.Panes.Settings.ConnectionsPaneView()]));
        context.AddCurrentUser();
        return context;
    }
}
