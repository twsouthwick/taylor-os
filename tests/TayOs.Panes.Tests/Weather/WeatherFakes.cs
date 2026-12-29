using AngleSharp.Dom;
using TayOs.Components.Panes.Weather;
using TayOs.Models;

namespace TayOs.Panes.Tests.Weather;

internal static class WeatherFakes
{
    public static readonly DateTimeOffset Now = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    public static readonly WeatherLocation Oregon = new(1, "Portland", "Oregon", "United States", 45.52, -122.68);
    public static readonly WeatherLocation Maine = new(2, "Portland", "Maine", "United States", 43.66, -70.26);
    public static readonly WeatherLocation Leeds = new(3, "Leeds", "England", "United Kingdom", 53.8, -1.55);
    public static readonly WeatherLocation Anchorage = new(4, "Anchorage", "Alaska", "United States", 61.22, -149.9);
    public static readonly CurrentWeather Estimate = new(Now.AddMinutes(-45), 10, null, 8, 91, 0);
    public static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    /// <summary>Today in Portland, Oregon (08:00 local at <see cref="Now"/>) and the next day.</summary>
    public static readonly WeatherForecast Forecast = new(Pacific,
        [new(Now, 10, 40, 8, 20), new(Now.AddHours(1), null, 45, 9, null)],
        [
            new(new(2026, 12, 22), 12, 4, 60, 15, 35, Now.AddMinutes(-30), Now.AddHours(8.5)),
            new(new(2026, 12, 23), 9, null, null, 10, 25, null, null),
        ]);

    /// <summary>
    /// Each hour cell of the hourly strip in <paramref name="root"/> as its day, time, condition, temperature, precipitation
    /// chance, wind and gusts, as a screen reader reads them.
    /// </summary>
    public static string[][] HourCells(IParentNode root) => root.QuerySelectorAll(".weather-hourly__hour").Select(cell => new[]
    {
        cell.QuerySelector(".weather-hourly__marks > span")!.TextContent,
        cell.QuerySelector(".weather-hourly__time")!.TextContent,
        cell.QuerySelector(".weather-condition > span")!.TextContent,
        cell.QuerySelector(".weather-hourly__temperature")!.TextContent,
        cell.QuerySelector(".weather-hourly__precipitation > span:last-child")!.TextContent,
        cell.QuerySelectorAll(".weather-hourly__wind")[0].TextContent,
        cell.QuerySelectorAll(".weather-hourly__wind")[1].TextContent,
    }).ToArray();

    /// <summary>
    /// Each hour of the hourly graph in <paramref name="root"/> as its day, time, condition, temperature, precipitation
    /// chance, wind and gusts, as a screen reader reads them.
    /// </summary>
    public static string[][] GraphHours(IParentNode root) => root.QuerySelectorAll(".weather-graph__hour").Select(cell => new[]
    {
        cell.QuerySelector(".weather-graph__marks > span")!.TextContent,
        cell.QuerySelector(".weather-graph__hour > time")!.TextContent,
        cell.QuerySelector(".weather-condition > span")!.TextContent,
        cell.QuerySelector(".weather-graph__temperature")!.TextContent,
        cell.QuerySelector(".weather-graph__chance")!.TextContent,
        cell.QuerySelectorAll(".weather-graph__wind")[0].TextContent,
        cell.QuerySelectorAll(".weather-graph__wind")[1].TextContent,
    }).ToArray();

    /// <summary>Three frames five minutes apart ending ten minutes before <see cref="Now"/>.</summary>
    public static RadarReport Radar(params RadarFrameState[] states)
    {
        states = states.Length > 0 ? states : [RadarFrameState.Precipitation, RadarFrameState.NoPrecipitation, RadarFrameState.Precipitation];
        var first = Now.AddMinutes(-10 - 5 * (states.Length - 1));
        return new(Now, RadarCoverage.Covered, states.Select((state, index) => new RadarFrame(first.AddMinutes(5 * index), state,
            state == RadarFrameState.Unavailable ? null : $"/weather/radar/images/frame{index}")).ToArray(), "/weather/radar/images/base");
    }

    public static WeatherAlert Alert(string id, AlertSeverity severity, DateTimeOffset? expires, DateTimeOffset? ends = null) =>
        new(id, $"{severity} Test Warning", severity, $"{id} headline", "Multnomah County", Now.AddHours(-1), expires, ends,
            "NWS Portland OR", new("https://www.weather.gov/pqr/"), "Heavy snow expected.", "Avoid travel.");

    public static AlertReport Alerts(params WeatherAlert[] alerts) => new(Now.AddMinutes(-2), AlertCoverage.Covered, alerts);

    public static readonly WeatherCredit OpenMeteo = new("Open-Meteo.com", "https://open-meteo.com/", "CC BY 4.0",
        "https://creativecommons.org/licenses/by/4.0/");

    public static WeatherReport Report(CurrentWeather? current = null, WeatherForecast? forecast = null) =>
        new(Now, current ?? Estimate, forecast ?? Forecast) { Credit = OpenMeteo };
}

internal sealed class WeatherInputsFake(params SavedWeatherPlace[] saved) : IWeatherPaneInputs, IWeatherSettingsInputs
{
    public List<SavedWeatherPlace> Places { get; } = [..saved];
    public List<long> Reads { get; } = [];
    public WeatherReport Report { get; set; } = WeatherFakes.Report();
    public Func<WeatherLocation, Task<WeatherReport>>? ReadOverride { get; set; }
    public RadarReport Radar { get; set; } = WeatherFakes.Radar();
    public Func<WeatherLocation, CancellationToken, Task<RadarReport>>? RadarOverride { get; set; }
    public List<long> RadarReads { get; } = [];
    public AlertReport Alerts { get; set; } = WeatherFakes.Alerts();
    public Func<WeatherLocation, CancellationToken, Task<AlertReport>>? AlertsOverride { get; set; }
    public List<long> AlertReads { get; } = [];
    public Dictionary<long, PlaceReadings> Latest { get; } = [];
    public TemperatureUnit? Unit { get; set; }
    public List<TemperatureUnit> UnitWrites { get; } = [];
    public string? Query { get; private set; }
    public Func<Task<IReadOnlyList<WeatherLocation>>>? SearchOverride { get; set; }

    public Func<Task>? ListGate { get; set; }

    public async Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct)
    {
        if (ListGate is { } gate) await gate();
        return Places.OrderByDescending(place => place.IsDefault).ToList();
    }

    public Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct)
    {
        Query = query;
        return SearchOverride?.Invoke() ?? Task.FromResult<IReadOnlyList<WeatherLocation>>([WeatherFakes.Oregon, WeatherFakes.Maine]);
    }

    public Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct)
    {
        var isDefault = !Places.Any(place => place.IsDefault);
        Places.Add(new(location, null, isDefault));
        return Task.FromResult(isDefault ? SaveWeatherPlaceResult.SavedAsDefault : SaveWeatherPlaceResult.Saved);
    }

    public Task<bool> RenameAsync(long id, string label, CancellationToken ct)
    {
        var index = Places.FindIndex(place => place.Location.Id == id);
        if (index < 0) return Task.FromResult(false);
        Places[index] = Places[index] with { Label = label.Length > 0 ? label : null };
        return Task.FromResult(true);
    }

    public Task<bool> RemoveAsync(long id, CancellationToken ct) =>
        Task.FromResult(Places.RemoveAll(place => place.Location.Id == id) != 0);

    public Task<bool> SetDefaultAsync(long id, CancellationToken ct)
    {
        for (var i = 0; i < Places.Count; i++)
            Places[i] = Places[i] with { IsDefault = Places[i].Location.Id == id };
        return Task.FromResult(true);
    }

    public Task<bool> ResumeAsync(long id, CancellationToken ct)
    {
        var index = Places.FindIndex(place => place.Location.Id == id && place.ResumeRequired);
        if (index < 0) return Task.FromResult(false);
        Places[index] = Places[index] with { ResumeRequired = false };
        return Task.FromResult(true);
    }

    public Task<WeatherReport> ReadWeatherAsync(WeatherLocation location, CancellationToken ct)
    {
        Reads.Add(location.Id);
        return ReadOverride?.Invoke(location) ?? Task.FromResult(Report);
    }

    public Task<RadarReport> ReadRadarAsync(WeatherLocation location, CancellationToken ct)
    {
        RadarReads.Add(location.Id);
        return RadarOverride?.Invoke(location, ct) ?? Task.FromResult(Radar);
    }

    public Task<AlertReport> ReadAlertsAsync(WeatherLocation location, CancellationToken ct)
    {
        AlertReads.Add(location.Id);
        return AlertsOverride?.Invoke(location, ct) ?? Task.FromResult(Alerts);
    }

    public Task<PlaceReadings> ReadLatestAsync(WeatherLocation location, CancellationToken ct) =>
        Task.FromResult(Latest.GetValueOrDefault(location.Id, PlaceReadings.None));

    public Task<TemperatureUnit?> ReadUnitAsync(CancellationToken ct) => Task.FromResult(Unit);

    public Task SetUnitAsync(TemperatureUnit unit, CancellationToken ct)
    {
        UnitWrites.Add(unit);
        Unit = unit;
        return Task.CompletedTask;
    }
}
