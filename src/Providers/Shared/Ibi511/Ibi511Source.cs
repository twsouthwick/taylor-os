using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Ibi511;

/// <summary>A keyed camera catalog and snapshot reader for an IBI Group 511 site, shared by its per-agency providers.</summary>
internal abstract class Ibi511Source(
    IntegrationProvider provider, Uri origin, string agency, ProviderHostKey key, IHttpClientFactory clients,
    TimeProvider clock, ILogger logger) : ITrafficCameraCatalog, ITrafficSnapshotReader, ICachedImageReader, IDisposable
{
    internal static string CatalogClient(string providerId) => $"{providerId}-catalog";
    internal static string SnapshotClient(string providerId) => $"{providerId}-snapshot";
    private const int MaxCatalogBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);
    // Both 511 sites return this PNG with HTTP 200 when a view has no image.
    private static readonly byte[] UnavailablePng =
        Convert.FromHexString("e608c39b77e5480ce13682b571638e4246ff519dd6c79402c393db5e273aab19");
    private readonly Lock _refreshLock = new();
    private Task<Catalog?>? _refresh;
    private long _attemptedAt;
    private Catalog? _lastGood;
    private int _disposed;
    private readonly PublicImageCache _images = new(new(provider.DisplayName,
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { origin.IdnHost }, $"/traffic/cameras/{provider.Id}/images")
    {
        IsPlaceholder = static image => image.ContentType == "image/png"
            && SHA256.HashData(image.Bytes.Span).AsSpan().SequenceEqual(UnavailablePng),
    }, () => clients.CreateClient(SnapshotClient(provider.Id)), clock, logger);

    public IntegrationProvider Provider => provider;
    public TrafficImageCredit Credit { get; } = new($"Camera image provided by {agency}", origin);
    public bool SupportsBrowsing => true;
    public string RoutePrefix => _images.RoutePrefix;
    public CachedImage? Read(Guid imageKey) => _images.Read(imageKey);

    protected static IntegrationProvider CameraProvider(string id, string name, string description) => new(id, name)
    {
        Description = description,
        Capabilities = [typeof(ITrafficCameraCatalog)],
        SetupCapabilities = [typeof(ITrafficCameraCatalog)],
        RequiresSetup = true,
    };

    public bool? IsListedInCache(string cameraId) =>
        Volatile.Read(ref _lastGood) is { } catalog && clock.GetElapsedTime(catalog.PublishedAt) < RefreshInterval
            ? catalog.ById.ContainsKey(cameraId) : null;

    public async Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(ITayOsUser user, string query, CancellationToken ct)
    {
        await RequireEnabledAsync(user, ct);
        query = query.Trim();
        if (query.Length == 0)
            return [];
        if (query.Length > ITrafficCameraCatalog.MaxQueryLength)
            query = query[..ITrafficCameraCatalog.MaxQueryLength];

        return [.. (await ReadCatalogAsync(ct)).ById.Values
            .Where(camera => camera.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(ITrafficCameraCatalog.MaxResults)];
    }

    public async Task<TrafficCameraListing?> FindAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await RequireEnabledAsync(user, ct);
        return (await ReadCatalogAsync(ct)).ById.GetValueOrDefault(cameraId);
    }

    public async Task<IReadOnlyList<TrafficCameraGroup>> ListGroupsAsync(ITayOsUser user, CancellationToken ct)
    {
        await RequireEnabledAsync(user, ct);
        return (await ReadCatalogAsync(ct)).Groups;
    }

    public async Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(ITayOsUser user, string groupId, CancellationToken ct)
    {
        await RequireEnabledAsync(user, ct);
        return (await ReadCatalogAsync(ct)).ByRoute.GetValueOrDefault(groupId) ?? [];
    }

    public async Task<IReadOnlyList<TrafficCameraListing>> ListLocatedAsync(ITayOsUser user, CancellationToken ct)
    {
        await RequireEnabledAsync(user, ct);
        return (await ReadCatalogAsync(ct)).Located;
    }

    public async Task<TrafficSnapshot> ReadAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await RequireEnabledAsync(user, ct);
        if (user.Features.Get<ITrafficCameras>() is not { } cameras || !await IsActiveAsync(cameras))
            return TrafficSnapshot.Unavailable;

        TrafficCameraListing? listed;
        try
        {
            listed = await FindAsync(user, cameraId, ct);
        }
        catch (TrafficCatalogUnavailableException)
        {
            return TrafficSnapshot.Unavailable;
        }
        if (listed is null)
            return TrafficSnapshot.NotListed;
        if (!await IsActiveAsync(cameras))
            return TrafficSnapshot.Unavailable;

        // Only validated numeric view IDs enter this path. The API's image URL is never used.
        return await _images.ReadAsync(new(origin, $"map/Cctv/{listed.CameraId}"), ct) is { } image
            ? new(TrafficSnapshotState.Available, image.Url, image.LastModified)
            : TrafficSnapshot.Unavailable;

        async Task<bool> IsActiveAsync(ITrafficCameras owned) => (await owned.ListAsync(ct))
            .Any(camera => camera.Source == provider.Id && camera.CameraId == cameraId && !camera.ResumeRequired);
    }

    private async Task RequireEnabledAsync(ITayOsUser user, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(provider, ct);
        if (!key.IsConfigured)
            throw new ProviderDisabledException(provider.DisplayName);
    }

    private async Task<Catalog> ReadCatalogAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task<Catalog?> refresh;
        lock (_refreshLock)
        {
            if (_refresh is null || (_refresh.IsCompleted && clock.GetElapsedTime(_attemptedAt) >= RefreshInterval))
            {
                _attemptedAt = clock.GetTimestamp();
                _refresh = RefreshAsync();
            }
            refresh = _refresh;
        }
        return await refresh.WaitAsync(ct) ?? throw new TrafficCatalogUnavailableException();
    }

    private async Task<Catalog?> RefreshAsync()
    {
        if (!key.TryGet(out var apiKey))
            throw new ProviderDisabledException(provider.DisplayName);

        // A caller abandoning its wait does not cancel the one daily attempt shared by all owners.
        using var deadline = new CancellationTokenSource(FetchTimeout, clock);
        using var suppression = SuppressInstrumentationScope.Begin();
        try
        {
            using var client = clients.CreateClient(CatalogClient(provider.Id));
            using var request = new HttpRequestMessage(HttpMethod.Get,
                new Uri(origin, $"api/v2/get/cameras?key={Uri.EscapeDataString(apiKey)}&format=json"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException(null, null, response.StatusCode);
            var bytes = await BoundedContent.ReadAsync(response.Content, MaxCatalogBytes, deadline.Token)
                ?? throw new InvalidDataException("The camera catalog exceeds its size limit.");
            Volatile.Write(ref _lastGood, Parse(bytes, clock.GetTimestamp()));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException
            or OperationCanceledException or UriFormatException)
        {
            // Upstream exceptions can contain the request URL or response text. Do not log or propagate them.
            logger.LogWarning("{Source} camera catalog refresh failed ({FailureType}, status {Status}).",
                provider.DisplayName, ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
        }
        return _lastGood;
    }

    private static Catalog Parse(byte[] bytes, long publishedAt)
    {
        var rows = JsonSerializer.Deserialize<CameraRow[]>(bytes)
            ?? throw new InvalidDataException("The camera catalog isn't an array.");
        var byId = new Dictionary<string, TrafficCameraListing>(StringComparer.Ordinal);
        var routes = new Dictionary<string, List<TrafficCameraListing>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row?.Location?.Trim() is not { Length: > 0 } name || row.Views is null)
                continue;
            var route = row.Roadway?.Trim();
            TrafficCameraLocation? location = row.Latitude is { } latitude && row.Longitude is { } longitude
                && new TrafficCameraLocation(latitude, longitude) is { IsValid: true } point ? point : null;
            foreach (var view in row.Views)
            {
                if (view is not { Id: > 0, Status: "Enabled" })
                    continue;

                var listing = new TrafficCameraListing(view.Id.ToString(CultureInfo.InvariantCulture),
                    view.Description?.Trim() is { Length: > 0 } description ? $"{name} - {description}" : name)
                {
                    Location = location,
                };
                if (!listing.IsValid || !byId.TryAdd(listing.CameraId, listing) || string.IsNullOrEmpty(route))
                    continue;

                if (!routes.TryGetValue(route, out var group))
                    routes.Add(route, group = []);
                group.Add(listing);
            }
        }
        return new(publishedAt, byId, [.. byId.Values.Where(camera => camera.Location.HasValue)],
            [.. routes.OrderBy(route => route.Key, StringComparer.OrdinalIgnoreCase)
                .Select(route => new TrafficCameraGroup(route.Key.ToLowerInvariant(), route.Key, route.Value.Count))],
            routes.ToDictionary(route => route.Key.ToLowerInvariant(), route => (IReadOnlyList<TrafficCameraListing>)route.Value,
                StringComparer.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _images.Dispose();
    }

    private sealed record CameraRow(string? Roadway, string? Location, double? Latitude, double? Longitude,
        [property: JsonRequired] ViewRow[]? Views);
    private sealed record ViewRow(long Id, string? Status, string? Description);
    private sealed record Catalog(long PublishedAt, Dictionary<string, TrafficCameraListing> ById, IReadOnlyList<TrafficCameraListing> Located,
        IReadOnlyList<TrafficCameraGroup> Groups, Dictionary<string, IReadOnlyList<TrafficCameraListing>> ByRoute);
}
