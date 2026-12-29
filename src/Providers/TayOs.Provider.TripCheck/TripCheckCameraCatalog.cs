using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.TripCheck;

internal sealed record TripCheckCamera(TrafficCameraListing Listing, string Route, Uri Image);

internal sealed class TripCheckCameraCatalog(
    IHttpClientFactory clients,
    [FromKeyedServices(TripCheckCameraCatalog.Id)] ProviderHostKey hostKey,
    TimeProvider clock,
    ILogger<TripCheckCameraCatalog> logger) : ITrafficCameraCatalog
{
    internal const string Id = "tripcheck";
    internal const string Client = "tripcheck-inventory";
    // ODOT serves its own camera stills from both hosts; partner-agency hosts stay excluded until reviewed.
    internal static readonly IReadOnlySet<string> ImageHosts =
        new HashSet<string>(["tripcheck.com", "www.tripcheck.com"], StringComparer.OrdinalIgnoreCase);
    private const int MaxFeedBytes = 8 * 1024 * 1024;
    private static readonly Uri InventoryUrl = new("https://api.odot.state.or.us/tripcheck/Cctv/Inventory");
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);
    internal static IntegrationProvider Registration { get; } = new(Id, "TripCheck (ODOT)")
    {
        Description = "Oregon highway camera snapshots",
        RequiresSetup = true,
        Capabilities = [typeof(ITrafficCameraCatalog)],
        SetupCapabilities = [typeof(ITrafficCameraCatalog)],
    };

    private readonly Lock _gate = new();
    private long _lastAttempt;
    private Task<Inventory?>? _refresh;
    private Inventory? _current;

    public IntegrationProvider Provider => Registration;
    public bool SupportsBrowsing => true;
    public bool? IsListedInCache(string cameraId) =>
        Volatile.Read(ref _current) is { } inventory && clock.GetElapsedTime(inventory.FetchedAt) < RefreshInterval
            ? inventory.ById.ContainsKey(cameraId) : null;

    public async Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(ITayOsUser user, string query, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        query = query.Trim();
        if (query.Length == 0)
            return [];
        if (query.Length > ITrafficCameraCatalog.MaxQueryLength)
            query = query[..ITrafficCameraCatalog.MaxQueryLength];
        var inventory = await ReadAsync(ct);
        return [.. inventory.ById.Values.Where(camera =>
                camera.Listing.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || camera.Route.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(ITrafficCameraCatalog.MaxResults).Select(camera => camera.Listing)];
    }

    public async Task<TrafficCameraListing?> FindAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        return (await FindCameraAsync(cameraId, ct))?.Listing;
    }

    public async Task<IReadOnlyList<TrafficCameraGroup>> ListGroupsAsync(ITayOsUser user, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        return (await ReadAsync(ct)).Groups;
    }

    public async Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(ITayOsUser user, string groupId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        return (await ReadAsync(ct)).ByRoute.GetValueOrDefault(groupId) ?? [];
    }

    public async Task<IReadOnlyList<TrafficCameraListing>> ListLocatedAsync(ITayOsUser user, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        return [.. (await ReadAsync(ct)).ById.Values.Select(camera => camera.Listing)
            .Where(listing => listing.Location is not null)];
    }

    internal async Task<TripCheckCamera?> FindCameraAsync(string cameraId, CancellationToken ct) =>
        (await ReadAsync(ct)).ById.GetValueOrDefault(cameraId);

    private async Task<Inventory> ReadAsync(CancellationToken ct)
    {
        if (!hostKey.TryGet(out var key))
            throw new ProviderDisabledException(Provider.DisplayName);

        ct.ThrowIfCancellationRequested();
        Task<Inventory?> refresh;
        lock (_gate)
        {
            if (_refresh is null || (_refresh.IsCompleted && clock.GetElapsedTime(_lastAttempt) >= RefreshInterval))
            {
                _lastAttempt = clock.GetTimestamp();
                _refresh = RefreshAsync(key);
            }
            refresh = _refresh;
        }
        return await refresh.WaitAsync(ct) ?? throw new TrafficCatalogUnavailableException();
    }

    private async Task<Inventory?> RefreshAsync(string key)
    {
        try
        {
            Volatile.Write(ref _current, await FetchAsync(key));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or XmlException
            or OperationCanceledException)
        {
            logger.LogWarning("Cannot refresh the TripCheck camera inventory ({FailureType}).", ex.GetType().Name);
        }
        return _current;
    }

    private async Task<Inventory> FetchAsync(string key)
    {
        using var deadline = new CancellationTokenSource(FetchTimeout, clock);
        using var client = clients.CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, InventoryUrl);
        if (key.AsSpan().ContainsAny('\r', '\n')
            || !request.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", key))
            throw new InvalidDataException("Invalid TripCheck subscription key.");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        var body = await BoundedContent.ReadAsync(response.Content, MaxFeedBytes, deadline.Token)
            ?? throw new InvalidDataException("The TripCheck camera inventory is too large.");
        using var stream = new MemoryStream(body, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var document = XDocument.Load(reader);
        var items = document.Element("CCTVInventoryMsg")?.Element("CCTVInventoryRequest")?.Elements("CCTVInventoryItem")
            ?? throw new InvalidDataException("Invalid TripCheck camera inventory.");

        Dictionary<string, TripCheckCamera> byId = new(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!ushort.TryParse(Value(item, "device-id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || Value(item, "device-name") is not { Length: > 0 and <= TrafficCameraListing.MaxNameLength } name
                || ReadImage(Value(item, "cctv-url")) is not { } image)
                continue;
            var listing = new TrafficCameraListing(id.ToString(CultureInfo.InvariantCulture), name)
            {
                Location = ReadLocation(item),
            };
            var route = Value(item, "route-id");
            byId.TryAdd(listing.CameraId, new(listing, string.IsNullOrEmpty(route) ? "Other" : route, image));
        }
        if (byId.Count == 0)
            throw new InvalidDataException("The TripCheck camera inventory lists no usable cameras.");

        var byRoute = byId.Values.GroupBy(camera => camera.Route, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<TrafficCameraListing>)Array.AsReadOnly(
                group.Select(camera => camera.Listing).ToArray()), StringComparer.Ordinal);
        return new(clock.GetTimestamp(), byId, Array.AsReadOnly(byRoute.Select(group => new TrafficCameraGroup(
            group.Key, group.Key, group.Value.Count)).ToArray()), byRoute);
    }

    private static Uri? ReadImage(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var image)
            || (image.Scheme != Uri.UriSchemeHttps && image.Scheme != Uri.UriSchemeHttp)
            || !image.IsDefaultPort || image.UserInfo.Length != 0
            || !ImageHosts.Contains(image.IdnHost) || image.AbsolutePath.Length <= 1)
            return null;
        // TripCheck redirects plain HTTP to HTTPS, so fetch the HTTPS address directly.
        return image.Scheme == Uri.UriSchemeHttps ? image
            : new UriBuilder(image) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
    }

    private static TrafficCameraLocation? ReadLocation(XElement item)
    {
        if (double.TryParse(Value(item, "latitude"), NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
            && double.TryParse(Value(item, "longitude"), NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude)
            && new TrafficCameraLocation(latitude, longitude) is { IsValid: true } location)
            return location;
        return null;
    }

    private static string? Value(XElement item, string name) => item.Element(name)?.Value.Trim();

    private sealed record Inventory(long FetchedAt, IReadOnlyDictionary<string, TripCheckCamera> ById,
        IReadOnlyList<TrafficCameraGroup> Groups, IReadOnlyDictionary<string, IReadOnlyList<TrafficCameraListing>> ByRoute);
}
