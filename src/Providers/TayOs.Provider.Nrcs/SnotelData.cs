using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TayOs.Mountains;

namespace TayOs.Provider.Nrcs;

/// <summary>
/// Each station's daily snow depth (<c>SNWD</c>) and snow water equivalent (<c>WTEQ</c>), shared across owners and read at
/// most once every <see cref="RefreshInterval"/> per station, including after a failure, which keeps the station's last good
/// report. Stations come only from the station list, which bounds the cache.
/// </summary>
internal sealed class SnotelData(IHttpClientFactory clients, TimeProvider clock, ILogger<SnotelData> logger)
{
    internal const int MaxDataBytes = 512 * 1024;
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(1);

    // Readings with these quality-control flags passed NRCS checks (V) or were corrected by NRCS staff (E). Any other flag,
    // such as suspect or estimated, or a reading without a flag, shows as unavailable.
    private static readonly HashSet<string> AcceptedFlags = new(StringComparer.Ordinal) { "V", "E" };
    private const double MaxDepthInches = 1200;
    private const double MaxWaterInches = 500;
    private const int ChangeDays = 7;

    private readonly ConcurrentDictionary<string, KeepLastGood<SnowDepthReport>> _stations = new(StringComparer.Ordinal);

    /// <exception cref="SnowDepthUnavailableException">The station can't be read and has no cached report.</exception>
    public async Task<SnowDepthReport> ReadAsync(SnotelStation station, CancellationToken ct)
    {
        var cache = _stations.GetOrAdd(station.Triplet, _ => new(clock, RefreshInterval));
        return await cache.ReadAsync(() =>
        {
            // The station's local day: a daily value is reported for the day it ends.
            var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(station.UtcOffset).DateTime);
            var url = new Uri(NrcsHttp.BaseUrl, $"data?stationTriplets={station.Triplet}&elements=SNWD,WTEQ&duration=DAILY"
                + $"&beginDate={Format(today.AddDays(-(ChangeDays + 1)))}&endDate={Format(today)}&returnFlags=true");
            return NrcsHttp.GetAsync(clients, clock, url, MaxDataBytes, body => Parse(body, station.Triplet));
        }, logger, "station data", ct) ?? throw new SnowDepthUnavailableException();
    }

    /// <summary>
    /// Reads the latest day's depth and water equivalent and the depth changes. Values that are missing, flagged, out of range
    /// or in an unexpected unit are null.
    /// </summary>
    /// <exception cref="InvalidDataException">The response isn't station data, or lists other stations but not this one.</exception>
    internal static SnowDepthReport Parse(byte[] body, string triplet)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The SNOTEL station data isn't an array.");

        var station = document.RootElement.EnumerateArray().FirstOrDefault(item => item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty("stationTriplet", out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() == triplet);
        if (station.ValueKind != JsonValueKind.Object)
            return document.RootElement.GetArrayLength() == 0
                ? new(null, null, null, null, null)
                : throw new InvalidDataException("The SNOTEL station data doesn't include the requested station.");
        if (!station.TryGetProperty("data", out var elements) || elements.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The SNOTEL station data has no elements.");

        var depth = new Dictionary<DateOnly, double>();
        var water = new Dictionary<DateOnly, double>();
        DateOnly? latest = null;
        foreach (var element in elements.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("stationElement", out var info) || info.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
                continue;
            var code = ReadString(info, "elementCode");
            var (series, max) = code switch
            {
                "SNWD" => (depth, MaxDepthInches),
                "WTEQ" => (water, MaxWaterInches),
                _ => (null, 0),
            };
            if (series is null)
                continue;
            var inches = ReadString(info, "storedUnitCode") == "in";

            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Object || ReadDate(value) is not { } date)
                    continue;
                if (latest is null || date > latest)
                    latest = date;
                if (inches && ReadValue(value) is { } reading && reading >= 0 && reading <= max && IsAccepted(value))
                    series[date] = reading;
            }
        }

        if (latest is not { } day)
            return new(null, null, null, null, null);
        double? today = depth.TryGetValue(day, out var current) ? current * 2.54 : null;
        return new(day, today, water.TryGetValue(day, out var swe) ? swe * 25.4 : null,
            Change(today, depth, day.AddDays(-1)), Change(today, depth, day.AddDays(-ChangeDays)));

        static double? Change(double? today, Dictionary<DateOnly, double> depth, DateOnly earlier) =>
            today is { } now && depth.TryGetValue(earlier, out var before) ? now - before * 2.54 : null;
    }

    private static string? ReadString(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsAccepted(JsonElement value) => ReadString(value, "qcFlag") is { } flag && AcceptedFlags.Contains(flag);

    private static double? ReadValue(JsonElement item) =>
        item.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            && double.IsFinite(number) ? number : null;

    private static DateOnly? ReadDate(JsonElement item) =>
        ReadString(item, "date") is { Length: >= 10 } text
            && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
