using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Wsdot;

/// <summary>A camera WSDOT lists, with the snapshot URL on <see cref="WsdotCameraCatalog.ImageHost"/>.</summary>
internal sealed record WsdotCamera(string Id, string Name, Uri Image);

/// <summary>
/// WSDOT's public highway camera RSS and optional KML locations, shared across owners. Successful reads are refreshed
/// independently after <see cref="RefreshInterval"/>. Each keeps its last good copy on failure and backs off for
/// <see cref="RetryInterval"/>.
/// Only items with an HTTPS snapshot on <see cref="ImageHost"/> are listed; item descriptions and update times are ignored.
/// </summary>
internal sealed class WsdotCameraCatalog(IHttpClientFactory clients, TimeProvider clock, ILogger<WsdotCameraCatalog> logger)
    : ITrafficCameraCatalog
{
    internal static IntegrationProvider Registration { get; } = new("wsdot", "WSDOT")
    {
        Description = "Washington State highway camera snapshots",
        Capabilities = [typeof(ITrafficCameraCatalog)],
        SetupCapabilities = [typeof(ITrafficCameraCatalog)],
    };

    internal const string Client = "wsdot-cameras";
    internal const string ImageHost = "images.wsdot.wa.gov";
    internal const int MaxFeedBytes = 8 * 1024 * 1024;
    internal static readonly Uri FeedUrl = new("https://apps.wsdot.wa.gov/traffic/api/HighwayCameras/rss.aspx");
    internal static readonly Uri LocationsUrl = new("https://wsdot.wa.gov/traffic/api/HighwayCameras/kml.aspx");
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    private readonly FeedCache<Catalog> _rss = new(clock, logger, "RSS");
    private readonly FeedCache<IReadOnlyDictionary<string, TrafficCameraLocation>> _locations = new(clock, logger, "KML");

    public IntegrationProvider Provider => Registration;
    public bool SupportsBrowsing => true;

    public bool? IsListedInCache(string cameraId) => _rss.Fresh is { } current
        ? current.ById.ContainsKey(cameraId) : null;

    public async Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(ITayOsUser user, string query, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        query = query.Trim();
        if (query.Length == 0)
            return [];
        if (query.Length > ITrafficCameraCatalog.MaxQueryLength)
            query = query[..ITrafficCameraCatalog.MaxQueryLength];

        var catalog = await ReadAsync(ct);
        return [.. catalog.Cameras.Where(camera => camera.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(ITrafficCameraCatalog.MaxResults).Select(camera => new TrafficCameraListing(camera.Id, camera.Name))];
    }

    public async Task<TrafficCameraListing?> FindAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        var catalog = await ReadAsync(ct);
        return catalog.ById.TryGetValue(cameraId, out var camera) ? new(camera.Id, camera.Name) : null;
    }

    public async Task<IReadOnlyList<TrafficCameraGroup>> ListGroupsAsync(ITayOsUser user, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        return (await ReadAsync(ct)).Groups.Summaries;
    }

    public async Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(ITayOsUser user, string groupId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        return (await ReadAsync(ct)).Groups.ById.GetValueOrDefault(groupId) ?? [];
    }

    public async Task<IReadOnlyList<TrafficCameraListing>> ListLocatedAsync(ITayOsUser user, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        var catalog = await ReadAsync(ct);
        // Without locations, nearby and map views can't tell "nothing here" from "unknown"; search and browse still work.
        var locations = await _locations.ReadAsync(token => FetchAsync(LocationsUrl, ParseLocations, token), ct)
            ?? throw new TrafficCatalogUnavailableException();

        List<TrafficCameraListing> located = [];
        foreach (var camera in catalog.Cameras)
        {
            if (locations.TryGetValue(camera.Id, out var location))
                located.Add(new(camera.Id, camera.Name) { Location = location });
        }
        return located;
    }

    /// <summary>The listed camera with <paramref name="cameraId"/> and its snapshot URL, without checking the owner's opt-in.</summary>
    /// <exception cref="TrafficCatalogUnavailableException">The catalog can't be read.</exception>
    internal async Task<WsdotCamera?> FindCameraAsync(string cameraId, CancellationToken ct) =>
        (await ReadAsync(ct)).ById.GetValueOrDefault(cameraId);

    private async Task<Catalog> ReadAsync(CancellationToken ct) =>
        await _rss.ReadAsync(token => FetchAsync(FeedUrl, stream =>
        {
            var cameras = Parse(stream);
            return new Catalog(cameras, cameras.ToDictionary(camera => camera.Id, StringComparer.Ordinal),
                WsdotCameraGroups.Create(cameras));
        }, token), ct) ?? throw new TrafficCatalogUnavailableException();

    private async Task<T> FetchAsync<T>(Uri url, Func<Stream, T> parse, CancellationToken ct)
    {
        // One deadline covers the headers and the body, so a stalled response can't hold the gate for every owner.
        using var deadline = new CancellationTokenSource(FetchTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var client = clients.CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The WSDOT camera feed returned {(int)response.StatusCode}.");
        var body = await BoundedContent.ReadAsync(response.Content, MaxFeedBytes, linked.Token)
            ?? throw new InvalidDataException("The WSDOT camera feed is too large.");
        using var stream = new MemoryStream(body, writable: false);
        return parse(stream);
    }

    /// <summary>Reads the RSS items into cameras, skipping items that aren't valid or aren't hosted on <see cref="ImageHost"/>.</summary>
    /// <exception cref="InvalidDataException">The feed isn't RSS or lists no valid camera.</exception>
    internal static IReadOnlyList<WsdotCamera> Parse(Stream stream)
    {
        var document = ReadXml(stream);
        var channel = document.Root is { Name.LocalName: "rss" } rss ? rss.Element("channel") : null;
        if (channel is null)
            throw new InvalidDataException("The WSDOT camera feed isn't RSS.");

        var cameras = new List<WsdotCamera>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in channel.Elements("item"))
        {
            var id = item.Element("guid")?.Value.Trim();
            var name = item.Element("title")?.Value.Trim();
            var link = item.Element("link")?.Value.Trim();
            if (IsValidId(id) && name is { Length: > 0 and <= TrafficCameraListing.MaxNameLength }
                && TryReadImage(link, out var image) && seen.Add(id))
                cameras.Add(new(id, name, image));
        }
        return cameras.Count > 0 ? cameras : throw new InvalidDataException("The WSDOT camera feed lists no valid cameras.");
    }

    private static IReadOnlyDictionary<string, TrafficCameraLocation> ParseLocations(Stream stream)
    {
        var document = ReadXml(stream);
        if (document.Root is not { Name.LocalName: "kml" } root)
            throw new InvalidDataException("The WSDOT locations feed isn't KML.");

        var ns = root.Name.Namespace;
        var locations = new Dictionary<string, TrafficCameraLocation>(StringComparer.Ordinal);
        foreach (var placemark in root.Descendants(ns + "Placemark"))
        {
            if (placemark.Attribute("id")?.Value is not { } key || !key.StartsWith("ID ", StringComparison.Ordinal))
                continue;
            var id = key[3..];
            var coordinates = placemark.Element(ns + "Point")?.Element(ns + "coordinates")?.Value
                .Split(',', StringSplitOptions.TrimEntries);
            if (!IsValidId(id) || coordinates is not { Length: 2 or 3 }
                || !TryReadNumber(coordinates[0], out var longitude) || !TryReadNumber(coordinates[1], out var latitude)
                || (coordinates.Length == 3 && !TryReadNumber(coordinates[2], out _)))
                continue;
            var location = new TrafficCameraLocation(latitude, longitude);
            if (location.IsValid)
                locations.TryAdd(id, location);
        }
        return locations.Count > 0 ? locations : throw new InvalidDataException("The WSDOT locations feed lists no valid locations.");

        static bool TryReadNumber(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private static XDocument ReadXml(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        });
        return XDocument.Load(reader);
    }

    private static bool IsValidId([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? id) =>
        id is { Length: > 0 and <= TrafficCameraListing.MaxIdLength }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool TryReadImage(string? link, out Uri image)
    {
        image = null!;
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || !string.Equals(uri.IdnHost, ImageHost, StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.Length <= 1)
            return false;
        image = uri;
        return true;
    }

    private sealed record Catalog(IReadOnlyList<WsdotCamera> Cameras, IReadOnlyDictionary<string, WsdotCamera> ById,
        WsdotCameraGroups Groups);

    private sealed class FeedCache<T>(TimeProvider clock, ILogger logger, string feedKind) where T : class
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private Entry? _current;
        private DateTimeOffset? _failedAt;

        public T? Fresh => Volatile.Read(ref _current) is { } entry && clock.GetUtcNow() - entry.FetchedAt < RefreshInterval
            ? entry.Value : null;

        public async Task<T?> ReadAsync(Func<CancellationToken, Task<T>> fetch, CancellationToken ct)
        {
            if (Fresh is { } current)
                return current;

            await _gate.WaitAsync(ct);
            try
            {
                if (Fresh is { } fresh)
                    return fresh;
                if (_failedAt is { } failed && clock.GetUtcNow() - failed < RetryInterval)
                    return _current?.Value;

                try
                {
                    var value = await fetch(ct);
                    _failedAt = null;
                    Volatile.Write(ref _current, new Entry(value, clock.GetUtcNow()));
                    return value;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException
                    or InvalidDataException or XmlException or OperationCanceledException)
                {
                    logger.LogWarning("Cannot refresh the WSDOT camera {FeedKind} feed ({FailureType}).", feedKind, ex.GetType().Name);
                    _failedAt = clock.GetUtcNow();
                    return _current?.Value;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        private sealed record Entry(T Value, DateTimeOffset FetchedAt);
    }
}
