using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using TayOs.Components.Panes.Weather;
using TayOs.Models;

namespace TayOs.Services.Weather;

internal interface IWeatherProvider
{
    Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct);
    Task<CurrentWeather?> ReadCurrentAsync(double latitude, double longitude, CancellationToken ct);
}

internal sealed class OpenMeteoProvider(IHttpClientFactory clients, WeatherRequestBudget budget,
    ILogger<OpenMeteoProvider> logger) : IWeatherProvider
{
    internal const string GeocodingClient = "weather-geocoding";
    internal const string ForecastClient = "weather-forecast";

    public Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct) =>
        FetchAsync<GeocodingReply, IReadOnlyList<WeatherLocation>>(GeocodingClient,
            QueryHelpers.AddQueryString("v1/search", new Dictionary<string, string?> { ["name"] = query, ["count"] = "10" }),
            reply =>
            {
                if (reply.Error) throw new InvalidDataException("Open-Meteo returned a geocoding error.");
                if (reply.Results is not { Length: > 0 } results) return [];

                var locations = results
                    .Where(result => result is { Name: not null, Latitude: not null, Longitude: not null })
                    .Select(result => new WeatherLocation(result.Id, result.Name!, result.Region, result.Country,
                        result.Latitude!.Value, result.Longitude!.Value))
                    .Where(location => location.IsValid).DistinctBy(location => location.Id).ToArray();
                return locations.Length > 0 ? locations : throw new InvalidDataException("Missing valid geocoding results.");
            }, ct);

    public Task<CurrentWeather?> ReadCurrentAsync(double latitude, double longitude, CancellationToken ct) =>
        FetchAsync<ForecastReply, CurrentWeather?>(ForecastClient,
            QueryHelpers.AddQueryString("v1/forecast", new Dictionary<string, string?>
            {
                ["latitude"] = latitude.ToString(CultureInfo.InvariantCulture),
                ["longitude"] = longitude.ToString(CultureInfo.InvariantCulture),
                ["current"] = "temperature_2m,apparent_temperature,wind_speed_10m,relative_humidity_2m,precipitation",
                ["temperature_unit"] = "celsius",
                ["wind_speed_unit"] = "kmh",
                ["precipitation_unit"] = "mm",
                ["timeformat"] = "unixtime",
            }), reply =>
            {
                if (reply.Error) throw new InvalidDataException("Open-Meteo returned a forecast error.");
                if (reply.Current is not { } current || current is
                    { Temperature: null, FeelsLike: null, WindSpeed: null, Humidity: null, Precipitation: null })
                    return null;

                if (current.Time is not { } time
                    || time < DateTimeOffset.MinValue.ToUnixTimeSeconds() || time > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                    throw new InvalidDataException("Missing or invalid model timestamp.");

                return new(DateTimeOffset.FromUnixTimeSeconds(time), current.Temperature, current.FeelsLike,
                    current.WindSpeed, current.Humidity, current.Precipitation);
            }, ct);

    private async Task<TResult> FetchAsync<TReply, TResult>(string clientName, string path, Func<TReply, TResult> parse,
        CancellationToken ct) where TReply : class
    {
        ct.ThrowIfCancellationRequested();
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
        [property: JsonPropertyName("admin1")] string? Region, string? Country);

    private sealed record ForecastReply(bool Error, ForecastCurrent? Current);

    private sealed record ForecastCurrent(long? Time,
        [property: JsonPropertyName("temperature_2m")] double? Temperature,
        [property: JsonPropertyName("apparent_temperature")] double? FeelsLike,
        [property: JsonPropertyName("wind_speed_10m")] double? WindSpeed,
        [property: JsonPropertyName("relative_humidity_2m")] double? Humidity, double? Precipitation);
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
