using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.DriveBC;

internal sealed record DriveBCCamera(TrafficCameraListing Listing, string Route, int Order, bool Available,
    string? Caption, string? Credit);

internal sealed partial class DriveBCCameraCatalog(IHttpClientFactory clients, TimeProvider clock, ILogger<DriveBCCameraCatalog> logger)
    : ITrafficCameraCatalog, IDisposable
{
    internal static IntegrationProvider Registration { get; } = new("drivebc", "DriveBC")
    {
        Description = "British Columbia highway camera snapshots",
        Capabilities = [typeof(ITrafficCameraCatalog)],
        SetupCapabilities = [typeof(ITrafficCameraCatalog)],
        RequiresSetup = true,
    };

    internal const string Client = "drivebc-cameras";
    internal const string Host = "www.drivebc.ca";
    internal const string Origin = "https://" + Host;
    private const int MaxFeedBytes = 4 * 1024 * 1024;
    private static readonly Uri FeedUrl = new(Origin + "/api/webcams/");
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Catalog? _current;
    private DateTimeOffset? _nextRefresh;

    public IntegrationProvider Provider => Registration;
    public bool SupportsBrowsing => true;
    public bool? IsListedInCache(string cameraId) =>
        Volatile.Read(ref _current) is { } catalog ? catalog.ById.ContainsKey(cameraId) : null;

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
            .Take(ITrafficCameraCatalog.MaxResults)];
    }

    public async Task<TrafficCameraListing?> FindAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        return (await FindCameraAsync(cameraId, ct))?.Listing;
    }

    public async Task<IReadOnlyList<TrafficCameraGroup>> ListGroupsAsync(ITayOsUser user, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        return (await ReadAsync(ct)).Groups;
    }

    public async Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(ITayOsUser user, string groupId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        return (await ReadAsync(ct)).ByRoute.GetValueOrDefault(groupId) ?? [];
    }

    public async Task<IReadOnlyList<TrafficCameraListing>> ListLocatedAsync(ITayOsUser user, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Registration, ct);
        return (await ReadAsync(ct)).Located;
    }

    internal async Task<DriveBCCamera?> FindCameraAsync(string cameraId, CancellationToken ct) =>
        (await ReadAsync(ct)).ById.GetValueOrDefault(cameraId);

    private async Task<Catalog> ReadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_nextRefresh is not { } next || clock.GetUtcNow() >= next)
            {
                try
                {
                    Volatile.Write(ref _current, await FetchAsync(_current, ct));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException
                    or InvalidDataException or JsonException or OperationCanceledException)
                {
                    logger.LogWarning("Cannot refresh the DriveBC camera catalog ({FailureType}, status {Status}).",
                        ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
                }
                _nextRefresh = clock.GetUtcNow() + RefreshInterval;
            }
            return _current ?? throw new TrafficCatalogUnavailableException();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Catalog> FetchAsync(Catalog? previous, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(FetchTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var client = clients.CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, FeedUrl);
        if (previous?.ETag is { } etag)
            request.Headers.IfNoneMatch.Add(etag);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        if (response.StatusCode == HttpStatusCode.NotModified && previous is not null)
            return response.Headers.ETag is { } updated ? previous with { ETag = updated } : previous;
        response.EnsureSuccessStatusCode();
        var bytes = await BoundedContent.ReadAsync(response.Content, MaxFeedBytes, linked.Token)
            ?? throw new InvalidDataException("The DriveBC camera catalog is too large.");
        using var document = JsonDocument.Parse(bytes);
        return Parse(document.RootElement, response.Headers.ETag);
    }

    private static Catalog Parse(JsonElement root, EntityTagHeaderValue? etag)
    {
        if (root.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The DriveBC camera catalog isn't an array.");

        var recognized = false;
        var cameras = new Dictionary<string, DriveBCCamera>(StringComparer.Ordinal);
        foreach (var row in root.EnumerateArray())
        {
            if (Property(row, "id") is not { ValueKind: JsonValueKind.Number } id || !id.TryGetInt64(out var number)
                || number <= 0 || Text(row, "name", TrafficCameraListing.MaxNameLength) is not { } name
                || Text(row, "highway", 24) is not { } highway
                || Property(row, "should_appear") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } visible)
                continue;
            recognized = true;
            if (!visible.GetBoolean())
                continue;

            var cameraId = number.ToString(CultureInfo.InvariantCulture);
            var route = Text(row, "highway_description", 200) is { } description
                ? highway == "0" ? description : $"Highway {highway} \u2014 {description}"
                : $"Highway {highway}";
            var order = Property(row, "highway_cam_order");
            var available = Property(row, "is_on").ValueKind == JsonValueKind.True
                && Property(row, "marked_stale").ValueKind != JsonValueKind.True
                && Property(row, "marked_delayed").ValueKind != JsonValueKind.True;
            var listing = new TrafficCameraListing(cameraId, name) { Location = Location(row) };
            cameras.TryAdd(cameraId, new(listing, route,
                order.ValueKind == JsonValueKind.Number && order.TryGetInt32(out var rank) ? rank : int.MaxValue,
                available, PlainText(row, "caption"), PlainText(row, "credit")));
        }
        if (!recognized)
            throw new InvalidDataException("The DriveBC camera catalog has no recognizable camera rows.");

        var byRoute = cameras.Values.GroupBy(camera => camera.Route, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(camera => camera.Order)
                .ThenBy(camera => camera.Listing.Name, StringComparer.Ordinal).Select(camera => camera.Listing).ToArray(),
                StringComparer.Ordinal);
        var listings = cameras.Values.Select(camera => camera.Listing).ToArray();
        return new(etag, cameras, listings, [.. listings.Where(camera => camera.Location.HasValue)], byRoute,
            [.. byRoute.Select(group => new TrafficCameraGroup(group.Key, group.Key, group.Value.Length))]);
    }

    private static TrafficCameraLocation? Location(JsonElement row)
    {
        var coordinates = Property(Property(row, "location"), "coordinates");
        if (coordinates.ValueKind != JsonValueKind.Array || coordinates.GetArrayLength() < 2
            || coordinates[0].ValueKind != JsonValueKind.Number || !coordinates[0].TryGetDouble(out var longitude)
            || coordinates[1].ValueKind != JsonValueKind.Number || !coordinates[1].TryGetDouble(out var latitude))
            return null;
        var location = new TrafficCameraLocation(latitude, longitude);
        return location.IsValid ? location : null;
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement element, string name, int maxLength) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value
            && value.GetString()?.Trim() is { Length: > 0 } text && text.Length <= maxLength ? text : null;

    private static string? PlainText(JsonElement row, string name) =>
        Text(row, name, 2048) is { } text
            && WebUtility.HtmlDecode(Markup().Replace(text, " ")).Trim() is { Length: > 0 } plain
            ? Whitespace().Replace(plain, " ") : null;

    [GeneratedRegex(@"<[^>]*>", RegexOptions.NonBacktracking)]
    private static partial Regex Markup();

    [GeneratedRegex(@"\s+", RegexOptions.NonBacktracking)]
    private static partial Regex Whitespace();

    public void Dispose() => _gate.Dispose();

    private sealed record Catalog(EntityTagHeaderValue? ETag, Dictionary<string, DriveBCCamera> ById,
        IReadOnlyList<TrafficCameraListing> Cameras, IReadOnlyList<TrafficCameraListing> Located,
        Dictionary<string, TrafficCameraListing[]> ByRoute, IReadOnlyList<TrafficCameraGroup> Groups);
}
