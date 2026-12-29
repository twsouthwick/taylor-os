using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using TayOs.Mountains;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Wsdot;

internal sealed class WsdotPassFeed(IHttpClientFactory clients, TimeProvider clock, ILogger<WsdotPassFeed> logger)
{
    internal const string Client = "wsdot-passes";
    private const int MaxFeedBytes = 128 * 1024;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);
    private static readonly Uri RssUrl = new("https://wsdot.wa.gov/traffic/api/MountainPassConditions/rss.aspx");
    private static readonly Uri KmlUrl = new("https://wsdot.wa.gov/traffic/api/MountainPassConditions/kml.aspx");
    private static readonly PassConditionsCredit Credit = new("WSDOT");
    private readonly Lock _gate = new();
    private Task<Snapshot?>? _refresh;
    private long _started;
    private Snapshot? _lastGood;

    internal async Task<IReadOnlyList<MountainPassCondition>?> ReadAsync(TrafficCameraLocation resort, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task<Snapshot?> refresh;
        lock (_gate)
        {
            if (_refresh is null || (_refresh.IsCompleted && clock.GetElapsedTime(_started) >= RefreshInterval))
            {
                _started = clock.GetTimestamp();
                _refresh = RefreshAsync();
            }
            refresh = _refresh;
        }
        var snapshot = await refresh.WaitAsync(ct);
        return snapshot is null ? null : PassConditions.Nearest(snapshot.Passes
            .Select(pass => (pass, distance: resort.DistanceInKilometers(pass.Location)))
            .Where(entry => entry.distance <= 60)
            .Select(entry => entry.pass.Condition with { Distance = entry.distance, IsStale = snapshot.IsStale }));
    }

    private async Task<Snapshot?> RefreshAsync()
    {
        // A resort card closing cancels its wait, not the shared refresh that other owners may be waiting for.
        using var deadline = new CancellationTokenSource(FetchTimeout, clock);
        try
        {
            var rss = FetchAsync(RssUrl, deadline.Token);
            var kml = FetchAsync(KmlUrl, deadline.Token);
            await Task.WhenAll(rss, kml);
            return _lastGood = new(WsdotPassParser.Parse(await rss, await kml, Credit), false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or XmlException
            or OperationCanceledException)
        {
            logger.LogWarning("Cannot refresh the WSDOT mountain pass feeds ({FailureType}).", ex.GetType().Name);
            return _lastGood is { } previous ? previous with { IsStale = true } : null;
        }
    }

    private async Task<byte[]> FetchAsync(Uri uri, CancellationToken ct)
    {
        using var client = clients.CreateClient(Client);
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return await BoundedContent.ReadAsync(response.Content, MaxFeedBytes, ct)
            ?? throw new InvalidDataException("The WSDOT mountain pass feed is too large.");
    }

    private sealed record Snapshot(IReadOnlyList<WsdotPass> Passes, bool IsStale);
}

internal sealed record WsdotPass(TrafficCameraLocation Location, MountainPassCondition Condition);

internal static partial class WsdotPassParser
{
    // Published WSDOT pass elevations (feet), keyed by the same IDs as the RSS and KML. Neither feed includes elevation:
    // https://data.wsdot.wa.gov/arcgis/rest/services/TravelInformation/TravelInfoMtPassReports/FeatureServer/0
    private static readonly IReadOnlyDictionary<string, int> ElevationFeet = new Dictionary<string, int>
    {
        ["1"] = 4102, ["2"] = 4675, ["3"] = 5430, ["5"] = 2600, ["6"] = 4250, ["7"] = 5477,
        ["8"] = 3107, ["9"] = 5575, ["10"] = 4061, ["11"] = 3022, ["12"] = 4500, ["13"] = 2672,
        ["14"] = 4020, ["15"] = 3252, ["16"] = 4310, ["17"] = 1377,
    };
    private static readonly XNamespace Kml = "http://www.opengis.net/kml/2.2";
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";

    internal static IReadOnlyList<WsdotPass> Parse(byte[] rss, byte[] kml, PassConditionsCredit credit)
    {
        var locations = Locations(ReadXml(kml));
        var channel = ReadXml(rss) is { Name.LocalName: "rss" } root ? root.Element("channel") : null;
        if (channel is null)
            throw new InvalidDataException("The WSDOT mountain pass feed isn't RSS.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var passes = new List<WsdotPass>();
        foreach (var item in channel.Elements("item"))
        {
            var id = item.Element("guid")?.Value.Trim();
            var name = item.Element("title")?.Value.Trim();
            if (id is null || !locations.TryGetValue(id, out var location) || name is not { Length: > 0 and <= 200 }
                || !TryLink(item.Element("link")?.Value.Trim(), out var link)
                || !TryUpdated(item, out var updated)
                || item.Element("description")?.Value is not { Length: > 0 } description)
                continue;

            var (road, restrictions, temperature) = ReadDescription(description);
            if ((road is null && restrictions.Count == 0 && temperature is null) || !seen.Add(id))
                continue;
            passes.Add(new(location, new(name, 0, ElevationFeet.TryGetValue(id, out var feet) ? feet * 0.3048 : null,
                road, restrictions, temperature, updated, link, credit)));
        }
        return passes.Count > 0 ? passes : throw new InvalidDataException("The WSDOT feeds list no joined pass reports.");
    }

    private static Dictionary<string, TrafficCameraLocation> Locations(XElement? root)
    {
        if (root?.Name != Kml + "kml")
            throw new InvalidDataException("The WSDOT mountain pass locations feed isn't KML.");

        var locations = new Dictionary<string, TrafficCameraLocation>(StringComparer.Ordinal);
        foreach (var placemark in root.Descendants(Kml + "Placemark"))
        {
            var coordinates = placemark.Element(Kml + "Point")?.Element(Kml + "coordinates")?.Value
                .Split(',', StringSplitOptions.TrimEntries);
            if (placemark.Attribute("id")?.Value is not { } key || !key.StartsWith("ID ", StringComparison.Ordinal)
                || coordinates is not { Length: 2 or 3 }
                || !Number(coordinates[0], out var longitude) || !Number(coordinates[1], out var latitude))
                continue;
            var location = new TrafficCameraLocation(latitude, longitude);
            if (location.IsValid)
                locations.TryAdd(key[3..], location);
        }
        return locations;
    }

    private static (string? Road, IReadOnlyList<PassDirectionRestriction> Restrictions, double? Temperature)
        ReadDescription(string description)
    {
        var sections = Breaks().Replace(description, "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        List<PassDirectionRestriction> restrictions = [];
        string? road = null;
        double? temperature = null;
        foreach (var section in sections)
        {
            var heading = Heading().Match(section);
            if (!heading.Success)
                continue;
            var label = heading.Groups[1].Value.Trim().TrimEnd(':');
            var text = WebUtility.HtmlDecode(Tags().Replace(section[heading.Length..], "")).Trim();
            if (text.Length == 0)
                continue;
            if (label.Equals("Conditions", StringComparison.OrdinalIgnoreCase))
                road = text;
            else if (label.Equals("Temperature", StringComparison.OrdinalIgnoreCase)
                && text.EndsWith("\u00b0F", StringComparison.OrdinalIgnoreCase) && Number(text[..^2], out var fahrenheit))
                temperature = (fahrenheit - 32) * 5 / 9;
            else if (Direction().IsMatch(label))
                restrictions.Add(new(label, text, Closed().IsMatch(text) ? PassRestrictionKind.Closed
                    : text.TrimEnd('.').Equals("No restrictions", StringComparison.OrdinalIgnoreCase) ? PassRestrictionKind.None
                    : PassRestrictionKind.Restricted));
        }
        return (road, restrictions, temperature);
    }

    private static bool TryUpdated(XElement item, out DateTimeOffset updated) =>
        DateTimeOffset.TryParse(item.Element(Atom + "updated")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out updated)
        || DateTimeOffset.TryParse(item.Element("pubDate")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out updated);

    private static bool TryLink(string? text, out Uri link)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && uri.UserInfo.Length == 0 && uri.IdnHost is "wsdot.com" or "wsdot.wa.gov"
            && uri.AbsolutePath.StartsWith("/travel/real-time/mountainpasses/", StringComparison.Ordinal))
        {
            link = uri;
            return true;
        }
        link = null!;
        return false;
    }

    private static bool Number(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static XElement? ReadXml(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader).Root;
    }

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Breaks();
    [GeneratedRegex(@"^\s*<strong>([^<]+)</strong>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Heading();
    [GeneratedRegex(@"<[^<>]*>", RegexOptions.NonBacktracking)]
    private static partial Regex Tags();
    [GeneratedRegex(@"^(North|South|East|West)bound$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Direction();
    [GeneratedRegex(@"\bclosed\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Closed();
}
