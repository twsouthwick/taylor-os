using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace TayOs.Provider.Nrcs;

/// <summary>
/// An active SNOTEL station. <paramref name="Elevation"/> is in metres and <paramref name="UtcOffset"/> is the station's data
/// time zone, which decides its local day.
/// </summary>
internal sealed record SnotelStation(string Triplet, string Id, string Name, double Latitude, double Longitude, double Elevation,
    TimeSpan UtcOffset)
{
    public Uri Link => new($"https://wcc.sc.egov.usda.gov/nwcc/site?sitenum={Id}");
}

/// <summary>A station chosen for a resort and its distance from the resort in metres.</summary>
internal sealed record SnotelMatch(SnotelStation Station, double Distance);

/// <summary>
/// The list of active SNOTEL stations, read with one network-wide request and shared across owners. It is refreshed at most
/// once every <see cref="RefreshInterval"/> and keeps the last good list on failure.
/// </summary>
internal sealed class SnotelStations(IHttpClientFactory clients, TimeProvider clock, ILogger<SnotelStations> logger)
{
    internal const int MaxCatalogBytes = 8 * 1024 * 1024;
    internal const int MaxStations = 5000;
    internal const double MaxDistance = 30_000;
    internal const double PreferredElevationRange = 600;
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);
    internal static readonly Uri CatalogUrl = new(NrcsHttp.BaseUrl,
        "stations?stationTriplets=*:*:SNTL&activeOnly=true&returnForecastPointMetadata=false&returnReservoirMetadata=false&returnStationElements=false");

    private const double FeetToMetres = 0.3048;
    private readonly KeepLastGood<IReadOnlyList<SnotelStation>> _catalog = new(clock, RefreshInterval, RetryInterval);

    /// <summary>The station list, or null when it has never been read.</summary>
    public Task<IReadOnlyList<SnotelStation>?> ReadAsync(CancellationToken ct) =>
        _catalog.ReadAsync(token => NrcsHttp.GetAsync(clients, clock, CatalogUrl, MaxCatalogBytes, Parse, token), logger, "station list", ct);

    /// <summary>
    /// The nearest station within <see cref="MaxDistance"/>, preferring the nearest one within
    /// <see cref="PreferredElevationRange"/> of <paramref name="elevation"/> when the resort has an elevation and one is in range.
    /// </summary>
    public static SnotelMatch? Nearest(IReadOnlyList<SnotelStation> stations, double latitude, double longitude, double? elevation)
    {
        var inRange = stations.Select(station => new SnotelMatch(station, Distance(latitude, longitude, station.Latitude, station.Longitude)))
            .Where(match => match.Distance <= MaxDistance)
            .OrderBy(match => match.Distance).ThenBy(match => match.Station.Triplet, StringComparer.Ordinal)
            .ToArray();
        if (inRange.Length == 0)
            return null;
        return elevation is { } resort
            ? inRange.FirstOrDefault(match => Math.Abs(match.Station.Elevation - resort) <= PreferredElevationRange) ?? inRange[0]
            : inRange[0];
    }

    /// <summary>The great-circle distance in metres.</summary>
    internal static double Distance(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        const double EarthRadius = 6_371_008.8;
        var dLatitude = double.DegreesToRadians(latitude2 - latitude1);
        var dLongitude = double.DegreesToRadians(longitude2 - longitude1);
        var a = Math.Pow(Math.Sin(dLatitude / 2), 2) + Math.Cos(double.DegreesToRadians(latitude1))
            * Math.Cos(double.DegreesToRadians(latitude2)) * Math.Pow(Math.Sin(dLongitude / 2), 2);
        return 2 * EarthRadius * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>Reads the stations, skipping entries that aren't valid active SNOTEL stations.</summary>
    /// <exception cref="InvalidDataException">The response isn't a station list or lists no valid station.</exception>
    internal static IReadOnlyList<SnotelStation> Parse(byte[] body)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The SNOTEL station list isn't an array.");

        var stations = new List<SnotelStation>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (stations.Count == MaxStations)
                break;
            if (TryRead(item, out var station) && seen.Add(station.Triplet))
                stations.Add(station);
        }
        return stations.Count > 0 ? stations : throw new InvalidDataException("The SNOTEL station list has no valid stations.");
    }

    private static bool TryRead(JsonElement item, out SnotelStation station)
    {
        station = null!;
        if (item.ValueKind != JsonValueKind.Object
            || ReadString(item, "stationTriplet") is not { } triplet
            || ReadString(item, "name")?.Trim() is not { Length: > 0 and <= 100 } name
            || ReadNumber(item, "latitude") is not { } latitude || latitude is < -90 or > 90
            || ReadNumber(item, "longitude") is not { } longitude || longitude is < -180 or > 180
            || ReadNumber(item, "elevation") is not { } feet || feet is < -1000 or > 30_000)
            return false;

        var parts = triplet.Split(':');
        if (parts is not [var id, var state, "SNTL"] || id.Length is 0 or > 8 || !id.All(char.IsAsciiDigit)
            || state.Length != 2 || !state.All(char.IsAsciiLetterUpper))
            return false;

        var offset = ReadNumber(item, "dataTimeZone") is { } hours && hours is >= -12 and <= 14
            ? TimeSpan.FromHours(hours) : TimeSpan.Zero;
        station = new(triplet, id, name, latitude, longitude, feet * FeetToMetres, offset);
        return true;
    }

    private static string? ReadString(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? ReadNumber(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            && double.IsFinite(number) ? number : null;
}
