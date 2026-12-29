using System.Globalization;
using System.Text.Json.Serialization;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Provider.OpenMeteo;

internal sealed class OpenMeteoSnowLink(OpenMeteoSnowForecast provider, OpenMeteoAvailability availability)
    : IFeatureProvider<ISkiResortFeatureContext>
{
    public ValueTask AddFeaturesAsync(ISkiResortFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var resort = context.Host;
        // NOAA's geographically restricted link replaces this worldwide default regardless of registration order.
        if (availability.Enabled && resort.Features.Get<ISnowForecastFeature>() is null)
            resort.Features.Set<ISnowForecastFeature>(new Forecast(provider, context.User.Providers,
                resort.Latitude, resort.Longitude, resort.Elevation));
        return next();
    }

    private sealed class Forecast(OpenMeteoSnowForecast provider, IUserProviders choices, double latitude,
        double longitude, double? elevation) : ISnowForecastFeature
    {
        public SnowForecastCredit Credit { get; } = new("Open-Meteo.com (CC BY 4.0)",
            new(FormattableString.Invariant($"https://open-meteo.com/en/docs#latitude={latitude:R}&longitude={longitude:R}&hourly=snowfall")));

        public async Task<SnowForecast?> ReadAsync(CancellationToken ct)
        {
            await choices.RequireEnabledAsync(OpenMeteoProvider.Registration, ct);
            return await provider.ReadSnowAsync(latitude, longitude, elevation, ct);
        }
    }
}

internal sealed class OpenMeteoSnowForecast(OpenMeteoProvider provider, TimeProvider clock) : IDisposable
{
    private readonly SnowForecastCache<(double Latitude, double Longitude, double? Elevation), SnowData> _snow =
        new(clock, TimeSpan.FromMinutes(15));

    internal async Task<SnowForecast> ReadSnowAsync(double latitude, double longitude, double? elevation, CancellationToken ct)
    {
        try
        {
            var data = await _snow.GetAsync((latitude, longitude, elevation),
                token => provider.FetchSnowAsync(latitude, longitude, elevation, token), ct);
            return SnowForecastIntervals.Summarize(data.Intervals, data.Zone, clock.GetUtcNow(), data.RetrievedAt,
                data.ValidUntil, snowLevel: null);
        }
        catch (WeatherUnavailableException)
        {
            throw new SnowForecastUnavailableException();
        }
    }

    public void Dispose() => _snow.Dispose();

    internal sealed record SnowData(SnowfallInterval[] Intervals, TimeZoneInfo Zone, DateTimeOffset RetrievedAt,
        DateTimeOffset ValidUntil);
}

internal sealed partial class OpenMeteoProvider
{
    internal Task<OpenMeteoSnowForecast.SnowData> FetchSnowAsync(double latitude, double longitude, double? elevation,
        CancellationToken ct)
    {
        var query = new Dictionary<string, string>
        {
            ["latitude"] = latitude.ToString("R", CultureInfo.InvariantCulture),
            ["longitude"] = longitude.ToString("R", CultureInfo.InvariantCulture),
            ["hourly"] = "snowfall",
            ["timezone"] = "auto",
            ["timeformat"] = "unixtime",
            ["forecast_days"] = "6",
        };
        if (elevation is { } metres)
            query["elevation"] = metres.ToString("R", CultureInfo.InvariantCulture);

        return FetchAsync<SnowReply, OpenMeteoSnowForecast.SnowData>(ForecastClient, WeatherHttp.Query("v1/forecast", query), reply =>
        {
            if (reply.Error || reply.Units?.Snowfall != "cm" || reply.Hourly?.Time is not { Length: > 0 } times
                || reply.Hourly.Snowfall is not { } amounts || amounts.Length != times.Length
                || times.Any(seconds => seconds < DateTimeOffset.MinValue.AddHours(1).ToUnixTimeSeconds()))
                throw new InvalidDataException("Invalid Open-Meteo snowfall series.");

            // Open-Meteo labels the accumulation with the end of the preceding hour.
            var intervals = times.Select((seconds, index) =>
            {
                var end = Instant(seconds);
                return new SnowfallInterval(end.AddHours(-1), end, amounts[index]);
            }).ToArray();
            return new(intervals, Zone(reply.Timezone, reply.UtcOffsetSeconds), clock.GetUtcNow(), intervals.Max(i => i.End));
        }, ct);
    }

    private sealed record SnowReply(bool Error, string? Timezone,
        [property: JsonPropertyName("utc_offset_seconds")] int? UtcOffsetSeconds,
        [property: JsonPropertyName("hourly_units")] SnowUnits? Units, SnowHourly? Hourly);
    private sealed record SnowUnits(string? Snowfall);
    private sealed record SnowHourly(long[]? Time, double?[]? Snowfall);
}
