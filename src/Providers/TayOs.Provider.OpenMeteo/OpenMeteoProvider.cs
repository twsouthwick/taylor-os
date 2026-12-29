using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Provider.OpenMeteo;

internal sealed partial class OpenMeteoProvider(IHttpClientFactory clients, WeatherRequestBudget budget, TimeProvider clock,
    ILogger<OpenMeteoProvider> logger, OpenMeteoAvailability availability) : IWeatherPlaceSearch
{
    internal static IntegrationProvider Registration { get; } = new("open-meteo", "Open-Meteo")
    {
        Description = "Weather and snowfall forecasts, and place search.",
        Capabilities = [typeof(IForecastFeature), typeof(IWeatherPlaceSearch), typeof(ISnowForecastFeature)]
    };

    internal const string GeocodingClient = "weather-geocoding";
    internal const string ForecastClient = "weather-forecast";

    public WeatherCredit Credit { get; } = new("Open-Meteo.com", "https://open-meteo.com/", "CC BY 4.0",
        "https://creativecommons.org/licenses/by/4.0/");

    public async Task<IReadOnlyList<WeatherLocation>> SearchAsync(ITayOsUser user, string query, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        return await FetchAsync<GeocodingReply, IReadOnlyList<WeatherLocation>>(GeocodingClient,
            WeatherHttp.Query("v1/search", new Dictionary<string, string> { ["name"] = query, ["count"] = "10" }),
            reply =>
            {
                if (reply.Error) throw new InvalidDataException("Open-Meteo returned a geocoding error.");
                if (reply.Results is not { Length: > 0 } results) return [];

                var locations = results
                    .Where(result => result is { Name: not null, Latitude: not null, Longitude: not null })
                    .Select(result => new WeatherLocation(result.Id, result.Name!, result.Region, result.Country,
                        result.Latitude!.Value, result.Longitude!.Value) { Elevation = result.Elevation })
                    .Where(location => location.IsValid).DistinctBy(location => location.Id).ToArray();
                return locations.Length > 0 ? locations : throw new InvalidDataException("Missing valid geocoding results.");
            }, ct);
    }

    public Task<WeatherReport> ReadWeatherAsync(double latitude, double longitude, CancellationToken ct) =>
        FetchAsync<ForecastReply, WeatherReport>(ForecastClient,
            WeatherHttp.Query("v1/forecast", new Dictionary<string, string>
            {
                ["latitude"] = latitude.ToString(CultureInfo.InvariantCulture),
                ["longitude"] = longitude.ToString(CultureInfo.InvariantCulture),
                ["current"] = "temperature_2m,apparent_temperature,wind_speed_10m,relative_humidity_2m,precipitation,weather_code,is_day",
                ["hourly"] = "temperature_2m,precipitation_probability,wind_speed_10m,wind_gusts_10m,weather_code,is_day",
                ["daily"] = "temperature_2m_max,temperature_2m_min,precipitation_probability_max,wind_speed_10m_max,"
                    + "wind_gusts_10m_max,sunrise,sunset,weather_code",
                ["forecast_hours"] = "48",
                ["forecast_days"] = "7",
                ["timezone"] = "auto",
                ["temperature_unit"] = "celsius",
                ["wind_speed_unit"] = "kmh",
                ["precipitation_unit"] = "mm",
                ["timeformat"] = "unixtime",
            }), reply =>
            {
                if (reply.Error) throw new InvalidDataException("Open-Meteo returned a forecast error.");
                return new(clock.GetUtcNow(), ParseCurrent(reply.Current), ParseForecast(reply));
            }, ct);

    private static CurrentWeather? ParseCurrent(ForecastCurrent? current)
    {
        if (current is null or
            { Temperature: null, FeelsLike: null, WindSpeed: null, Humidity: null, Precipitation: null, WeatherCode: null })
            return null;

        return new(Instant(current.Time ?? throw new InvalidDataException("Missing model timestamp.")),
            current.Temperature, current.FeelsLike, current.WindSpeed, current.Humidity, current.Precipitation)
        {
            Condition = ParseCondition(current.WeatherCode),
            IsDay = ParseIsDay(current.IsDay),
        };
    }

    private static WeatherForecast? ParseForecast(ForecastReply reply)
    {
        if (reply.Hourly?.Time is not { Length: > 0 } && reply.Daily?.Time is not { Length: > 0 })
            return null;

        var zone = Zone(reply.Timezone, reply.UtcOffsetSeconds);
        var hours = reply.Hourly is { Time: { Length: > 0 } hourTimes } hourly
            ? hourTimes.Select((time, index) => new HourlyForecast(Instant(time),
                    At(hourly.Temperature, index, hourTimes), At(hourly.PrecipitationChance, index, hourTimes),
                    At(hourly.WindSpeed, index, hourTimes), At(hourly.WindGusts, index, hourTimes))
                {
                    Condition = ParseCondition(At(hourly.WeatherCode, index, hourTimes)),
                    IsDay = ParseIsDay(At(hourly.IsDay, index, hourTimes)),
                })
                .DistinctBy(hour => hour.Time).OrderBy(hour => hour.Time).ToArray()
            : [];
        var days = reply.Daily is { Time: { Length: > 0 } dayTimes } daily
            ? dayTimes.Select((time, index) => new DailyForecast(
                    DailyDate(time, reply.UtcOffsetSeconds, zone),
                    At(daily.High, index, dayTimes), At(daily.Low, index, dayTimes),
                    At(daily.PrecipitationChance, index, dayTimes), At(daily.WindSpeed, index, dayTimes),
                    At(daily.WindGusts, index, dayTimes), OptionalInstant(At(daily.Sunrise, index, dayTimes)),
                    OptionalInstant(At(daily.Sunset, index, dayTimes)))
                {
                    Condition = ParseCondition(At(daily.WeatherCode, index, dayTimes)),
                })
                .DistinctBy(day => day.Date).OrderBy(day => day.Date).ToArray()
            : [];
        return new(zone, hours, days);
    }

    // Open-Meteo's WMO weather interpretation codes, including its daily most-severe condition.
    private static WeatherCondition? ParseCondition(int? code) => code switch
    {
        null => null,
        0 => WeatherCondition.Clear,
        1 => WeatherCondition.MostlyClear,
        2 => WeatherCondition.PartlyCloudy,
        3 => WeatherCondition.Cloudy,
        45 or 48 => WeatherCondition.Fog,
        51 or 53 or 55 => WeatherCondition.Drizzle,
        56 or 57 => WeatherCondition.FreezingDrizzle,
        61 or 63 or 65 => WeatherCondition.Rain,
        66 or 67 => WeatherCondition.FreezingRain,
        71 or 73 or 75 or 77 or 85 or 86 => WeatherCondition.Snow,
        80 or 81 or 82 => WeatherCondition.Showers,
        95 or 96 or 97 or 99 => WeatherCondition.Thunderstorm,
        _ => WeatherCondition.Unknown,
    };

    private static bool? ParseIsDay(int? value) => value switch
    {
        0 => false,
        1 => true,
        _ => null,
    };

    // Open-Meteo starts each day at midnight in the response's fixed UTC offset, even across a DST change.
    private static DateOnly DailyDate(long time, int? offsetSeconds, TimeZoneInfo zone) =>
        DateOnly.FromDateTime((offsetSeconds is { } seconds && Math.Abs(seconds) <= MaxOffsetSeconds
            ? Instant(time).ToOffset(TimeSpan.FromSeconds(seconds))
            : TimeZoneInfo.ConvertTime(Instant(time), zone)).DateTime);

    private const int MaxOffsetSeconds = 14 * 60 * 60;

    private static TimeZoneInfo Zone(string? name, int? offsetSeconds)
    {
        if (name is { Length: > 0 and <= 64 } && TimeZoneInfo.TryFindSystemTimeZoneById(name, out var zone))
            return zone;
        if (offsetSeconds is not { } seconds || Math.Abs(seconds) > MaxOffsetSeconds)
            throw new InvalidDataException("Missing or invalid forecast time zone.");

        // Without a recognised zone, a fixed offset still keeps times in the place's local clock.
        var offset = TimeSpan.FromSeconds(seconds);
        var label = $"UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset.Duration():hh\\:mm}";
        return TimeZoneInfo.CreateCustomTimeZone(label, offset, label, label);
    }

    private static T? At<T>(T?[]? values, int index, long[] times) where T : struct =>
        values is null ? null
        : values.Length == times.Length ? values[index]
        : throw new InvalidDataException("Forecast series lengths differ.");

    private static DateTimeOffset? OptionalInstant(long? time) => time is { } value ? Instant(value) : null;

    private static DateTimeOffset Instant(long time) =>
        time >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && time <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(time)
            : throw new InvalidDataException("Invalid forecast timestamp.");

    private async Task<TResult> FetchAsync<TReply, TResult>(string clientName, string path, Func<TReply, TResult> parse,
        CancellationToken ct) where TReply : class
    {
        ct.ThrowIfCancellationRequested();
        if (!availability.Enabled)
            throw new WeatherUnavailableException();

        if (!budget.TryAcquire())
        {
            logger.LogWarning("Open-Meteo request budget exhausted for {WeatherEndpoint}.", clientName);
            throw new WeatherUnavailableException();
        }

        using var client = clients.CreateClient(clientName);
        try
        {
            using var response = await client.GetAsync(path, ct);
            response.EnsureSuccessStatusCode();
            var reply = await response.Content.ReadFromJsonAsync<TReply>(ct)
                ?? throw new InvalidDataException("Missing Open-Meteo response.");
            return parse(reply);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Open-Meteo {WeatherEndpoint} failed ({FailureType}, status {Status}).",
                clientName, ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
            throw new WeatherUnavailableException();
        }
    }

    private sealed record GeocodingReply(bool Error, GeocodingLocation[]? Results);

    private sealed record GeocodingLocation(long Id, string? Name, double? Latitude, double? Longitude,
        [property: JsonPropertyName("admin1")] string? Region, string? Country, double? Elevation);

    private sealed record ForecastReply(bool Error, string? Timezone,
        [property: JsonPropertyName("utc_offset_seconds")] int? UtcOffsetSeconds,
        ForecastCurrent? Current, ForecastHourly? Hourly, ForecastDaily? Daily);

    private sealed record ForecastCurrent(long? Time,
        [property: JsonPropertyName("temperature_2m")] double? Temperature,
        [property: JsonPropertyName("apparent_temperature")] double? FeelsLike,
        [property: JsonPropertyName("wind_speed_10m")] double? WindSpeed,
        [property: JsonPropertyName("relative_humidity_2m")] double? Humidity, double? Precipitation,
        [property: JsonPropertyName("weather_code")] int? WeatherCode,
        [property: JsonPropertyName("is_day")] int? IsDay);

    private sealed record ForecastHourly(long[]? Time,
        [property: JsonPropertyName("temperature_2m")] double?[]? Temperature,
        [property: JsonPropertyName("precipitation_probability")] double?[]? PrecipitationChance,
        [property: JsonPropertyName("wind_speed_10m")] double?[]? WindSpeed,
        [property: JsonPropertyName("wind_gusts_10m")] double?[]? WindGusts,
        [property: JsonPropertyName("weather_code")] int?[]? WeatherCode,
        [property: JsonPropertyName("is_day")] int?[]? IsDay);

    private sealed record ForecastDaily(long[]? Time,
        [property: JsonPropertyName("temperature_2m_max")] double?[]? High,
        [property: JsonPropertyName("temperature_2m_min")] double?[]? Low,
        [property: JsonPropertyName("precipitation_probability_max")] double?[]? PrecipitationChance,
        [property: JsonPropertyName("wind_speed_10m_max")] double?[]? WindSpeed,
        [property: JsonPropertyName("wind_gusts_10m_max")] double?[]? WindGusts,
        long?[]? Sunrise, long?[]? Sunset,
        [property: JsonPropertyName("weather_code")] int?[]? WeatherCode);
}

internal sealed class WeatherRequestBudget(TimeProvider clock)
{
    private readonly Queue<long> _requests = new();

    public bool TryAcquire()
    {
        lock (_requests)
        {
            var now = clock.GetTimestamp();
            while (_requests.TryPeek(out var oldest) && clock.GetElapsedTime(oldest, now) >= TimeSpan.FromHours(1))
                _requests.Dequeue();

            // Conservatively below the free-tier limits, shared across both API clients in this process.
            if (_requests.Count >= 250) return false;
            _requests.Enqueue(now);
            return true;
        }
    }
}

/// <summary>Binds Open-Meteo's forecast to every place, unless this server doesn't allow Open-Meteo.</summary>
internal sealed class OpenMeteoForecastLink(OpenMeteoProvider provider, OpenMeteoAvailability availability)
    : IFeatureProvider<IWeatherPlaceFeatureContext>
{
    public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        // Every read would fail, so don't advertise a forecast that can't be served.
        if (availability.Enabled)
            context.Host.Features.Set<IForecastFeature>(new Forecast(provider, context.User.Providers, context.Host.Latitude, context.Host.Longitude));
        return next();
    }

    private sealed class Forecast(OpenMeteoProvider provider, IUserProviders choices, double latitude, double longitude) : IForecastFeature
    {
        public WeatherCredit Credit => provider.Credit;

        public async Task<WeatherReport> ReadWeatherAsync(CancellationToken ct)
        {
            await choices.RequireEnabledAsync(OpenMeteoProvider.Registration, ct);
            return await provider.ReadWeatherAsync(latitude, longitude, ct);
        }
    }
}

internal sealed record OpenMeteoAvailability(bool Enabled);

public static class OpenMeteoExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds Open-Meteo place search as the <see cref="IWeatherPlaceSearch"/>, and a link that gives every saved place an
        /// <see cref="IForecastFeature"/> carrying Open-Meteo's credit, since its forecasts cover the whole globe. When this
        /// server doesn't allow Open-Meteo, places get no forecast feature.
        /// </summary>
        public ITayOsBuilder AddOpenMeteo()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(WeatherRequestBudget)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<WeatherRequestBudget>();
            var availability = new OpenMeteoAvailability(
                bool.TryParse(builder.Builder.Configuration["Weather:AllowNonCommercialOpenMeteo"], out var enabled) && enabled);
            services.TryAddSingleton(availability);
            services.TryAddSingleton<OpenMeteoProvider>();
            services.TryAddSingleton<OpenMeteoSnowForecast>();
            services.TryAddSingleton<IWeatherPlaceSearch>(provider => provider.GetRequiredService<OpenMeteoProvider>());
            WeatherHttp.AddClient(services, OpenMeteoProvider.GeocodingClient, "Weather:GeocodingUrl", 128 * 1024);
            WeatherHttp.AddClient(services, OpenMeteoProvider.ForecastClient, "Weather:ForecastUrl", 128 * 1024);
            var provider = availability.Enabled
                ? OpenMeteoProvider.Registration with { SetupCapabilities = [typeof(IWeatherPlaceSearch)] }
                : OpenMeteoProvider.Registration with { Description = "Forecasts and place search are unavailable on this server." };
            return builder.AddIntegrationProvider(provider)
                .AddFeatureProvider<IWeatherPlaceFeatureContext, OpenMeteoForecastLink>()
                .AddFeatureProvider<ISkiResortFeatureContext, OpenMeteoSnowLink>();
        }
    }
}
