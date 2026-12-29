using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml;
using Microsoft.Extensions.Logging;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Provider.Noaa;

internal sealed class NwsSnowLink(NwsSnowForecast provider) : IFeatureProvider<ISkiResortFeatureContext>
{
    public ValueTask AddFeaturesAsync(ISkiResortFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var resort = context.Host;
        if (NwsSnowCoverage.Covers(resort.Latitude, resort.Longitude))
            resort.Features.Set<ISnowForecastFeature>(new Forecast(provider, context.User.Providers, resort.Latitude, resort.Longitude));
        return next();
    }

    private sealed class Forecast(NwsSnowForecast provider, IUserProviders choices, double latitude, double longitude) : ISnowForecastFeature
    {
        public SnowForecastCredit Credit { get; } = new("National Weather Service",
            new(FormattableString.Invariant($"https://forecast.weather.gov/MapClick.php?lat={latitude:R}&lon={longitude:R}")));

        public async Task<SnowForecast?> ReadAsync(CancellationToken ct)
        {
            await choices.RequireEnabledAsync(NoaaExtensions.Registration, ct);
            return await provider.ReadAsync(latitude, longitude, ct);
        }
    }
}

internal sealed class NwsSnowForecast(IHttpClientFactory clients, TimeProvider clock, ILogger<NwsSnowForecast> logger) : IDisposable
{
    private readonly SnowForecastCache<string, Point> _points = new(clock, TimeSpan.FromHours(24));
    private readonly SnowForecastCache<Grid, GridData> _grids = new(clock, TimeSpan.FromMinutes(15));

    public async Task<SnowForecast> ReadAsync(double latitude, double longitude, CancellationToken ct)
    {
        var coordinates = FormattableString.Invariant($"{latitude:0.0000},{longitude:0.0000}");
        try
        {
            using var client = clients.CreateClient(NwsAlertProvider.AlertsClient);
            var point = await _points.GetAsync(coordinates, async token =>
            {
                var result = await ReadPropertiesAsync<PointReply>(client, $"points/{coordinates}", token);
                if (result.GridId is not { Length: 3 } office || !office.All(char.IsAsciiLetterUpper)
                    || result.GridX is not >= 0 || result.GridY is not >= 0 || result.TimeZone is null)
                    throw new InvalidDataException("Missing or invalid NWS gridpoint metadata.");
                return new(new(office, result.GridX.Value, result.GridY.Value), TimeZoneInfo.FindSystemTimeZoneById(result.TimeZone));
            }, ct);
            var data = await _grids.GetAsync(point.Grid, async token =>
            {
                // Construct a path on the configured origin; never follow an upstream URL.
                var grid = point.Grid;
                var result = await ReadPropertiesAsync<GridReply>(client,
                    FormattableString.Invariant($"gridpoints/{grid.Office}/{grid.X},{grid.Y}"), token);
                if (!TryInterval(result.ValidTimes, out _, out var until) || result.UpdateTime is not { } asOf)
                    throw new InvalidDataException("Missing or invalid NWS grid forecast validity.");
                var snowfall = ReadIntervals(result.SnowfallAmount, "wmoUnit:mm")
                    .Select(interval => new SnowfallInterval(interval.Start, interval.End, interval.Value * 0.1)).ToArray();
                return new(snowfall, [.. ReadIntervals(result.SnowLevel, "wmoUnit:m")], asOf, until);
            }, ct);

            var now = clock.GetUtcNow();
            var level = data.Levels.FirstOrDefault(interval => interval.Start <= now && now < interval.End).Value;
            return SnowForecastIntervals.Summarize(data.Snowfall, point.Zone, now, data.AsOf, data.ValidUntil,
                now < data.ValidUntil ? level : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException
            or TimeZoneNotFoundException or InvalidTimeZoneException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("NWS snow forecast failed ({FailureType}, status {Status}).",
                ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
            throw new SnowForecastUnavailableException();
        }
    }

    private static async Task<T> ReadPropertiesAsync<T>(HttpClient client, string path, CancellationToken ct) where T : class
    {
        using var response = await client.GetAsync(path, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Envelope<T>>(ct))?.Properties
            ?? throw new InvalidDataException("Missing NWS response properties.");
    }

    private static IEnumerable<GridInterval> ReadIntervals(Series? series, string unit)
    {
        if (series?.Values is not { Length: > 0 } values)
            yield break;
        if (series.Uom != unit)
            throw new InvalidDataException("Unexpected NWS snow units.");
        foreach (var value in values)
        {
            if (!TryInterval(value.ValidTime, out var start, out var end))
                throw new InvalidDataException("Invalid NWS forecast interval.");
            yield return new(start, end, value.Value);
        }
    }

    private static bool TryInterval(string? value, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        var separator = value?.IndexOf('/') ?? -1;
        if (value is null || separator < 1
            || !DateTimeOffset.TryParse(value.AsSpan(0, separator), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out start))
            return false;
        try
        {
            end = start + XmlConvert.ToTimeSpan(value[(separator + 1)..]);
            return end > start;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException or OverflowException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _points.Dispose();
        _grids.Dispose();
    }

    private sealed record Envelope<T>(T? Properties);
    private sealed record PointReply(string? GridId, int? GridX, int? GridY, string? TimeZone);
    private sealed record GridReply(DateTimeOffset? UpdateTime, string? ValidTimes, Series? SnowfallAmount, Series? SnowLevel);
    private sealed record Series(string? Uom, Interval[]? Values);
    private sealed record Interval(string? ValidTime, double? Value);
    private readonly record struct Grid(string Office, int X, int Y);
    private sealed record Point(Grid Grid, TimeZoneInfo Zone);
    private readonly record struct GridInterval(DateTimeOffset Start, DateTimeOffset End, double? Value);
    private sealed record GridData(SnowfallInterval[] Snowfall, GridInterval[] Levels,
        DateTimeOffset AsOf, DateTimeOffset ValidUntil);
}
