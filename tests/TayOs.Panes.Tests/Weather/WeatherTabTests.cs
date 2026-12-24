using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherTabTests
{
    private static readonly DateTimeOffset Now = WeatherFakes.Now;
    private static readonly WeatherLocation Oregon = WeatherFakes.Oregon;
    private static readonly WeatherLocation Maine = WeatherFakes.Maine;
    private static readonly CurrentWeather Estimate = WeatherFakes.Estimate;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(700);

    [Fact]
    public async Task SearchShowsBothMatchesAndSavesOnlyTheExplicitChoice()
    {
        var inputs = new WeatherInputsFake();
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        await tab.Find("#weather-query").InputAsync("Portland");
        await tab.Find("form").SubmitAsync();

        Assert.Equal("Portland", inputs.Query);
        Assert.Equal(["Portland, Oregon, United States", "Portland, Maine, United States"],
            tab.FindAll("[aria-labelledby=weather-results-title] li strong").Select(result => result.TextContent.Trim()));
        Assert.Empty(inputs.Places);
        Assert.Empty(inputs.Reads);
        Assert.NotEmpty(tab.FindAll("a[href='https://www.geonames.org/']"));

        await tab.Find("button[aria-label='Save Portland, Maine, United States']").ClickAsync(new());

        Assert.Equal(Maine, Assert.Single(inputs.Places).Location);
        Assert.Equal(Maine.Id, Assert.Single(inputs.Reads));
        Assert.Contains("Portland, Maine, United States", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
    }

    [Fact]
    public async Task DefaultCanBeRenamedAndRemovedWithoutAutomaticallyChoosingAnother()
    {
        var inputs = new WeatherInputsFake(new(Oregon, "Home", true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Equal(Oregon.Id, Assert.Single(inputs.Reads));
        await tab.Find("#weather-place-label").InputAsync("West coast");
        await tab.Find("[aria-labelledby=weather-manage-title] form").SubmitAsync();
        Assert.Contains("West coast", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);

        Assert.Equal("Remove place: West coast", tab.Find(".action-confirmation button").GetAttribute("aria-label"));
        await Button(tab, "Remove place");
        await Button(tab, "Confirm removal");
        Assert.Contains("Choose a saved place", tab.Find("[data-state=weather-choose-default]").TextContent);
        Assert.Empty(tab.FindAll("[aria-labelledby=weather-conditions-title]"));
        Assert.Equal(Oregon.Id, Assert.Single(inputs.Reads));

        await tab.Find("button[aria-label='View weather for Portland, Maine, United States']").ClickAsync(new());
        await Button(tab, "Set as default");
        Assert.True(Assert.Single(inputs.Places).IsDefault);
        Assert.Empty(tab.FindAll("[data-state=weather-choose-default]"));
    }

    [Fact]
    public async Task AgesEstimatesInPlaceAndDistinguishesRealZeroMissingAndUnavailable()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        var conditions = () => tab.Find("[aria-labelledby=weather-conditions-title]");

        Assert.Contains("Model estimates", conditions().TextContent);
        Assert.Equal(Estimate.ModelTime.ToString("O"), conditions().QuerySelector("time")?.GetAttribute("datetime"));
        Assert.Equal(["10 °C", "Unavailable", "8 km/h", "91 %", "0 mm"],
            conditions().QuerySelectorAll("dd").Select(reading => reading.TextContent));
        Assert.NotNull(conditions().QuerySelector("a[href='https://open-meteo.com/']"));
        Assert.DoesNotContain("Stale", conditions().TextContent);

        clock.Advance(TimeSpan.FromMinutes(15));
        tab.WaitForAssertion(() => Assert.Contains("Stale", conditions().TextContent));
        Assert.Single(inputs.Reads);

        inputs.Report = inputs.Report with { Current = null };
        await Button(tab, "Refresh weather");
        Assert.NotNull(tab.Find("[data-state=weather-unavailable]"));
        Assert.DoesNotContain("Stale", conditions().TextContent);
        Assert.Empty(conditions().QuerySelectorAll("time, dd"));
    }

    [Fact]
    public async Task SwitchingPlacesDiscardsThePreviousPlacesLateRefresh()
    {
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        var late = new TaskCompletionSource<WeatherReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        inputs.ReadOverride = location => location.Id == Oregon.Id ? late.Task
            : Task.FromResult(WeatherFakes.Report(Estimate with { Temperature = 3 }));
        var refresh = Button(tab, "Refresh weather");
        tab.WaitForElement("[data-state=weather-loading]");

        await tab.Find("button[aria-label='View weather for Portland, Maine, United States']").ClickAsync(new());
        late.SetResult(WeatherFakes.Report(Estimate with { Temperature = 15 }));
        await refresh;

        var detail = tab.Find("[aria-labelledby=weather-conditions-title]");
        Assert.Contains("Portland, Maine", detail.TextContent);
        Assert.Equal("3 °C", detail.QuerySelector("dd")?.TextContent);
    }

    [Fact]
    public async Task ForecastShowsPlaceTimesMissingValuesAndSource()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        var forecast = Render(context).Find("[aria-labelledby=weather-forecast-title]");

        Assert.Contains("Times in America/Los_Angeles.", forecast.TextContent);
        Assert.Equal(Now.ToString("O"), forecast.QuerySelector(".weather-forecast__source time")?.GetAttribute("datetime"));
        Assert.Contains("Tue 22 Dec 08:00", forecast.QuerySelector(".weather-forecast__source")!.TextContent);
        Assert.Equal([["Tue 08:00", "10 °C", "40 %", "8 km/h", "20 km/h"], ["Tue 09:00", "Unavailable", "45 %", "9 km/h", "Unavailable"]],
            Rows(forecast, "weather-hourly-title"));
        Assert.Equal([
                ["Tue 22 Dec", "12 °C", "4 °C", "60 %", "15 km/h", "35 km/h", "07:30", "16:30"],
                ["Wed 23 Dec", "9 °C", "Unavailable", "Unavailable", "10 km/h", "25 km/h", "Unavailable", "Unavailable"],
            ], Rows(forecast, "weather-daily-title"));
        Assert.NotNull(forecast.QuerySelector("a[href='https://open-meteo.com/']"));
    }

    [Fact]
    public async Task TheReportsOwnCreditIsShownWithItsConditionsAndForecast()
    {
        var credit = new WeatherCredit("Example Weather", "https://weather.example.com/", "CC0", "https://example.com/licence");
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Report = WeatherFakes.Report() with { Credit = credit } };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        foreach (var view in new[] { "weather-conditions-title", "weather-forecast-title" })
        {
            var card = tab.Find($"[aria-labelledby={view}]");
            Assert.Equal("Weather data by Example Weather", card.QuerySelector("a[href='https://weather.example.com/']")?.TextContent);
            Assert.Null(card.QuerySelector("a[href='https://open-meteo.com/']"));
        }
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

        Assert.Equal(["Sun 01:00 (UTC-04:00)", "Sun 01:00 (UTC-05:00)", "Sun 02:00"],
            Rows(forecast, "weather-hourly-title").Select(row => row[0]));
        Assert.Contains("unavailable", forecast.QuerySelector("[data-state=weather-daily-unavailable]")!.TextContent);
    }

    [Fact]
    public async Task SavedFahrenheitPreferenceAppliesToConditionsAndForecastAndCanBeChanged()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Unit = TemperatureUnit.Fahrenheit };
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        string[] Readings() => tab.FindAll("[aria-labelledby=weather-conditions-title] dd").Select(dd => dd.TextContent).ToArray();

        Assert.Equal(["50 °F", "Unavailable", "5 mph", "91 %", "0 in"], Readings());
        Assert.Equal(["Tue 08:00", "50 °F", "40 %", "5 mph", "12 mph"],
            Rows(tab.Find("[aria-labelledby=weather-forecast-title]"), "weather-hourly-title")[0]);
        Assert.True(tab.Find("input[value=Fahrenheit]").HasAttribute("checked"));

        await tab.Find("input[value=Celsius]").ChangeAsync(new() { Value = "Celsius" });

        Assert.Equal([TemperatureUnit.Celsius], inputs.UnitWrites);
        Assert.Equal("10 °C", Readings()[0]);
        Assert.Equal("10 °C", Rows(tab.Find("[aria-labelledby=weather-forecast-title]"), "weather-hourly-title")[0][1]);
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
    public async Task RadarShowsTheLatestFrameAndCanStepOrPlayThroughFrames()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        var radar = () => tab.Find("[aria-labelledby=weather-radar-title]");
        string? Shown() => radar().QuerySelector(".weather-radar__frame:not([hidden])")?.GetAttribute("src");

        Assert.Contains("Latest frame captured Tue 22 Dec 07:50 place time", radar().TextContent);
        Assert.Equal(Now.AddMinutes(-10).ToString("O"), radar().QuerySelector(".weather-radar__source time")?.GetAttribute("datetime"));
        Assert.Equal("/weather/radar/images/frame2", Shown());
        Assert.Equal("/weather/radar/images/base", radar().QuerySelector("img:not(.weather-radar__frame)")?.GetAttribute("src"));
        Assert.Equal(["07:40", "07:45", "07:50"], radar().QuerySelectorAll(".weather-radar__frames button").Select(b => b.TextContent.Trim()));
        Assert.Equal("true", radar().QuerySelector("button[aria-label='Show radar at 07:50']")?.GetAttribute("aria-current"));
        Assert.Contains("Precipitation intensity", radar().QuerySelector("figure")!.TextContent);
        Assert.NotNull(radar().QuerySelector("a[href='https://www.weather.gov/gis/cloudgiswebservices']"));
        Assert.Empty(radar().QuerySelectorAll("[data-state]"));

        await tab.Find("button[aria-label='Show radar at 07:45, no precipitation']").ClickAsync(new());
        Assert.Equal("/weather/radar/images/frame1", Shown());
        Assert.NotNull(radar().QuerySelector("[data-state=weather-radar-no-precipitation]"));

        await Button(tab, "Play");
        clock.Advance(FrameInterval);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame2", Shown()));
        clock.Advance(FrameInterval);
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame0", Shown()));

        await Button(tab, "Pause");
        clock.Advance(FrameInterval * 3);
        Assert.Equal("/weather/radar/images/frame0", Shown());
        Assert.DoesNotContain("Delayed", radar().TextContent);

        clock.Advance(TimeSpan.FromMinutes(20));
        tab.WaitForAssertion(() => Assert.Contains("Delayed", radar().TextContent));
        Assert.Single(inputs.RadarReads);
    }

    [Fact]
    public async Task RadarImageErrorsShowUnavailableStatesAndRefreshRetriesTheSameUrls()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true));
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        await tab.Find(".weather-radar__frame:not([hidden])").TriggerEventAsync("onerror", EventArgs.Empty);
        Assert.Empty(tab.FindAll(".weather-radar__frame:not([hidden])"));
        Assert.NotNull(tab.Find("[data-state=weather-radar-frame-unavailable]"));
        await tab.Find("img.weather-radar__layer:not(.weather-radar__frame)").TriggerEventAsync("onerror", EventArgs.Empty);
        Assert.NotNull(tab.Find("[data-state=weather-radar-no-base-map]"));

        await tab.Find("button[aria-label='Show radar at 07:45, no precipitation']").ClickAsync(new());
        Assert.NotNull(tab.Find("[data-state=weather-radar-no-precipitation]"));

        Assert.Null(tab.Find("[aria-label='Show radar at 07:50, unavailable']").GetAttribute("aria-current"));
        Assert.NotEmpty(tab.FindAll("[data-state=weather-radar-no-base-map]"));
        await Button(tab, "Refresh radar");
        tab.WaitForAssertion(() => Assert.Equal("/weather/radar/images/frame2",
            tab.Find(".weather-radar__frame:not([hidden])").GetAttribute("src")));
        Assert.Equal("/weather/radar/images/base", tab.Find("img.weather-radar__layer:not(.weather-radar__frame)").GetAttribute("src"));
        Assert.Empty(tab.FindAll("[data-state=weather-radar-frame-unavailable], [data-state=weather-radar-no-base-map]"));
    }

    [Fact]
    public async Task SlowRadarDoesNotBlockWeatherAndFollowsTheSelectedPlace()
    {
        var inputs = new WeatherInputsFake(new(Oregon, null, true), new(Maine, null, false));
        // Completing on the renderer's dispatcher runs Oregon's continuation inline, so the assertions see its outcome.
        var late = new TaskCompletionSource<RadarReport>();
        var oregonCancelled = CancellationToken.None;
        inputs.RadarOverride = (location, ct) =>
        {
            if (location.Id != Oregon.Id) return Task.FromResult(inputs.Radar);
            oregonCancelled = ct;
            return late.Task;
        };
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
        Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
        Assert.NotNull(tab.Find("[data-state=weather-radar-loading]"));

        await tab.Find("button[aria-label='View weather for Portland, Maine, United States']").ClickAsync(new());
        Assert.True(oregonCancelled.IsCancellationRequested);
        await tab.InvokeAsync(() => late.SetResult(WeatherFakes.Radar(RadarFrameState.Precipitation)));

        Assert.Equal(3, tab.FindAll(".weather-radar__frames button").Count);
        Assert.Contains("Portland, Maine", tab.Find(".weather-radar__map").GetAttribute("aria-label"));
        Assert.Equal([Oregon.Id, Maine.Id], inputs.RadarReads);
    }

    [Fact]
    public async Task RadarDistinguishesNoCoverageFailuresAndUnavailableFrames()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Radar = RadarReport.NotCovered(Now) };
        await using (var context = CreateContext(inputs))
        {
            var tab = Render(context);
            Assert.Contains("United States", tab.Find("[data-state=weather-radar-no-coverage]").TextContent);
            Assert.Empty(tab.FindAll("[aria-labelledby=weather-radar-title]"));
            Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));
        }

        inputs.RadarOverride = (_, _) => Task.FromException<RadarReport>(new RadarUnavailableException());
        await using (var context = CreateContext(inputs))
        {
            var tab = Render(context);
            Assert.Contains("temporarily unavailable", tab.Find("[data-state=weather-radar-unavailable]").TextContent);
            Assert.Contains("10 °C", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);

            inputs.RadarOverride = null;
            inputs.Radar = WeatherFakes.Radar(RadarFrameState.Precipitation, RadarFrameState.Unavailable);
            await Button(tab, "Try again");
            var radar = tab.Find("[aria-labelledby=weather-radar-title]");
            Assert.NotNull(radar.QuerySelector("[data-state=weather-radar-frame-unavailable]"));
            Assert.Null(radar.QuerySelector(".weather-radar__frame:not([hidden])"));
            Assert.NotNull(radar.QuerySelector("button[aria-label='Show radar at 07:50, unavailable']"));

            inputs.RadarOverride = (_, _) => Task.FromException<RadarReport>(new RadarUnavailableException());
            await Button(tab, "Refresh radar");
            Assert.NotNull(tab.Find("[data-state=weather-radar-refresh-failed]"));
            Assert.Equal(2, tab.FindAll(".weather-radar__frames button").Count);
        }
    }

    [Fact]
    public async Task AlertsShowSeverityExpirationAndIssuerAndHideExpiredAlerts()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true))
        {
            Alerts = WeatherFakes.Alerts(
                WeatherFakes.Alert("extreme", AlertSeverity.Extreme, Now.AddHours(3)),
                WeatherFakes.Alert("moderate", AlertSeverity.Moderate, Now.AddMinutes(5), Now.AddMinutes(30)),
                WeatherFakes.Alert("open-ended", AlertSeverity.Unknown, null)),
        };
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        var alerts = () => tab.Find("[aria-labelledby=weather-alerts-title]");

        var items = alerts().QuerySelectorAll("li.weather-alerts__alert");
        Assert.Equal(["Extreme", "Moderate", "Unknown"], items.Select(item => item.GetAttribute("data-severity")));
        Assert.Contains("Extreme", items[0].QuerySelector("h3")!.TextContent);
        Assert.Contains("extreme headline", items[0].TextContent);
        Assert.Contains(items[0].QuerySelectorAll("dd time"), time => time.GetAttribute("datetime") == Now.AddHours(3).ToString("O"));
        Assert.Equal("Tue 22 Dec 11:00", AlertFact(items[0], "Expires"));
        Assert.Equal("Tue 22 Dec 08:30", AlertFact(items[1], "Ends"));
        Assert.Null(AlertFact(items[2], "Expires"));
        Assert.Contains("Severity unknown", items[2].TextContent);
        var issuer = items[0].QuerySelector("a[href='https://www.weather.gov/pqr/']");
        Assert.Equal("NWS Portland OR", issuer?.TextContent);
        Assert.Contains("Avoid travel.", items[0].QuerySelector("details")!.TextContent);

        clock.Advance(TimeSpan.FromMinutes(5));
        tab.WaitForAssertion(() => Assert.Equal(["Extreme", "Unknown"],
            alerts().QuerySelectorAll("li.weather-alerts__alert").Select(item => item.GetAttribute("data-severity"))));
        Assert.Single(inputs.AlertReads);

        inputs.Alerts = WeatherFakes.Alerts();
        await Button(tab, "Refresh alerts");
        Assert.Contains("No active alerts for Portland, Oregon", tab.Find("[data-state=weather-alerts-none]").TextContent);
        Assert.Equal(2, inputs.AlertReads.Count);
    }

    [Fact]
    public async Task AlertsDistinguishNoCoverageAndFailuresWithoutBlockingWeather()
    {
        var inputs = new WeatherInputsFake(new SavedWeatherPlace(Oregon, null, true)) { Alerts = AlertReport.NotCovered(Now) };
        await using (var context = CreateContext(inputs))
        {
            var tab = Render(context);
            Assert.Contains("United States", tab.Find("[data-state=weather-alerts-no-coverage]").TextContent);
            Assert.Empty(tab.FindAll("[aria-labelledby=weather-alerts-title]"));
            Assert.Empty(tab.FindAll("[data-state=weather-alerts-none]"));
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
            Assert.Empty(tab.FindAll("[data-state=weather-alerts-none]"));
            Assert.NotEmpty(tab.FindAll("[aria-labelledby=weather-forecast-title]"));

            inputs.AlertsOverride = null;
            inputs.Alerts = WeatherFakes.Alerts(WeatherFakes.Alert("a", AlertSeverity.Severe, Now.AddHours(1)));
            await tab.Find("button[aria-label='Try loading weather alerts again']").ClickAsync(new());
            Assert.Single(tab.FindAll("li.weather-alerts__alert"));

            inputs.AlertsOverride = (_, _) => Task.FromException<AlertReport>(new AlertsUnavailableException());
            await Button(tab, "Refresh alerts");
            Assert.NotNull(tab.Find("[data-state=weather-alerts-refresh-failed]"));
            Assert.Single(tab.FindAll("li.weather-alerts__alert"));
        }

        // A failed refresh with nothing still active must not read as an all-clear.
        inputs.AlertsOverride = null;
        inputs.Alerts = WeatherFakes.Alerts();
        await using (var context = CreateContext(inputs))
        {
            var tab = Render(context);
            Assert.NotNull(tab.Find("[data-state=weather-alerts-none]"));

            inputs.AlertsOverride = (_, _) => Task.FromException<AlertReport>(new AlertsUnavailableException());
            await Button(tab, "Refresh alerts");
            Assert.Contains("temporarily unavailable", tab.Find("[data-state=weather-alerts-unavailable]").TextContent);
            Assert.Empty(tab.FindAll("[data-state=weather-alerts-none]"));
            Assert.Empty(tab.FindAll("[aria-labelledby=weather-alerts-title]"));
        }
    }

    private static string? AlertFact(AngleSharp.Dom.IElement alert, string name) =>
        alert.QuerySelectorAll("dt").FirstOrDefault(term => term.TextContent == name)?.NextElementSibling?.TextContent.Trim();

    private static string[][] Rows(AngleSharp.Dom.IElement forecast, string heading) =>
        forecast.QuerySelectorAll($"[aria-labelledby={heading}] tbody tr")
            .Select(row => row.Children.Select(cell => cell.TextContent.Trim()).ToArray()).ToArray();

    private static Task Button(IRenderedComponent<WeatherTab> tab, string name) =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == name).ClickAsync(new());

    private static IRenderedComponent<WeatherTab> Render(BunitContext context) => context.Render<WeatherTab>(parameters => parameters
        .Add(tab => tab.Title, "Weather")
        .Add(tab => tab.Context, new([], null, default, default)));

    private static BunitContext CreateContext(WeatherInputsFake inputs, FakeTimeProvider? clock = null)
    {
        var context = new BunitContext();
        context.Services.AddLogging().AddSingleton<IWeatherPaneInputs>(inputs)
            .AddSingleton<TimeProvider>(clock ?? new(Now)).AddSingleton(Substitute.For<IPaneFailures>());
        return context;
    }
}
