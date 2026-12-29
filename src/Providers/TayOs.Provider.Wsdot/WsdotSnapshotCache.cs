using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Traffic;

namespace TayOs.Provider.Wsdot;

/// <summary>
/// Fetches WSDOT camera snapshots from <see cref="WsdotCameraCatalog.ImageHost"/> and keeps validated bytes in a bounded
/// memory cache under unguessable keys. The snapshots are public and credential-free, so the cache is shared across owners.
/// A snapshot is reused for at most <see cref="MaxReuse"/>, or less when the response says so, and then revalidated with
/// its <c>ETag</c> and <c>Last-Modified</c>. A failure is remembered for <see cref="FailureLifetime"/>.
/// </summary>
internal sealed class WsdotSnapshotCache : IDisposable
{
    internal const string Client = "wsdot-snapshots";
    internal const string RoutePrefix = "/traffic/cameras/images";
    internal const int MaxImageBytes = 2 * 1024 * 1024;
    internal const long MaxCacheBytes = 32 * 1024 * 1024;
    internal const int MaxConcurrentDownloads = 4;
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan MaxReuse = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan FailureLifetime = TimeSpan.FromSeconds(60);

    // A replaced snapshot stays readable by key for a while, so a page that rendered it before a refresh still loads it.
    internal static readonly TimeSpan ImageLifetime = TimeSpan.FromMinutes(15);

    private readonly IHttpClientFactory _clients;
    private readonly TimeProvider _clock;
    private readonly ILogger<WsdotSnapshotCache> _logger;
    private readonly MemoryCache _images;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<TrafficSnapshot>>> _inFlight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _downloads = new(MaxConcurrentDownloads);

    public WsdotSnapshotCache(IHttpClientFactory clients, TimeProvider clock, ILogger<WsdotSnapshotCache> logger)
    {
        (_clients, _clock, _logger) = (clients, clock, logger);
        _images = new(new MemoryCacheOptions { SizeLimit = MaxCacheBytes, Clock = new CacheClock(clock) });
    }

    /// <summary>The cached image for <paramref name="key"/>, or null when it's unknown or expired. Never fetches.</summary>
    internal CachedImage? Read(Guid key) => _images.TryGetValue(key, out CachedImage? image) ? image : null;

    /// <summary>
    /// The current snapshot at <paramref name="image"/>, reusing a fresh copy or revalidating a stale one. Only HTTPS URLs on
    /// <see cref="WsdotCameraCatalog.ImageHost"/> are fetched. A caller's cancellation stops its wait, not the bounded download.
    /// </summary>
    internal async Task<TrafficSnapshot> ReadAsync(Uri image, CancellationToken ct)
    {
        if (!IsApproved(image))
            return TrafficSnapshot.Unavailable;

        var url = image.AbsoluteUri;
        if (Failed(url))
            return TrafficSnapshot.Unavailable;
        if (Current(url) is { } current && _clock.GetUtcNow() < current.FreshUntil)
            return current.Snapshot;

        var download = _inFlight.GetOrAdd(url, _ => new(() => DownloadAsync(url, image)));
        return await download.Value.WaitAsync(ct);
    }

    internal static bool IsApproved(Uri image) =>
        image.IsAbsoluteUri && image.Scheme == Uri.UriSchemeHttps && image.IsDefaultPort && image.UserInfo.Length == 0
        && string.Equals(image.IdnHost, WsdotCameraCatalog.ImageHost, StringComparison.OrdinalIgnoreCase);

    private bool Failed(string url) =>
        _failures.TryGetValue(url, out var failedAt) && _clock.GetUtcNow() - failedAt < FailureLifetime;

    /// <summary>The entry for <paramref name="url"/> while its bytes are still cached.</summary>
    private Entry? Current(string url) =>
        _entries.TryGetValue(url, out var entry) && _images.TryGetValue(entry.Key, out _) ? entry : null;

    private async Task<TrafficSnapshot> DownloadAsync(string url, Uri image)
    {
        // The deadline includes time spent queued behind other downloads.
        using var timeout = new CancellationTokenSource(FetchTimeout, _clock);
        var admitted = false;
        try
        {
            await _downloads.WaitAsync(timeout.Token);
            admitted = true;
            var previous = Current(url);
            if (previous is not null && _clock.GetUtcNow() < previous.FreshUntil)
                return previous.Snapshot;

            using var request = new HttpRequestMessage(HttpMethod.Get, image);
            request.Headers.Accept.ParseAdd("image/jpeg, image/png, image/gif, image/webp");
            if (previous?.ETag is { } etag)
                request.Headers.IfNoneMatch.Add(etag);
            if (previous?.LastModified is { } lastModified)
                request.Headers.IfModifiedSince = lastModified;

            var client = _clients.CreateClient(Client);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var now = _clock.GetUtcNow();
            if (response.StatusCode == HttpStatusCode.NotModified && previous is not null)
            {
                // A 304 without cache headers keeps the policy of the response it validated.
                var policy = CachePolicy.Read(response, now) ?? previous.Policy;
                if (policy.Reuse(response, now) is not { } reused)
                    return Fail(url, "no-store");
                if (!Renew(previous.Key))
                    return Fail(url, "cache full");
                var revalidated = previous with { Policy = policy, FreshUntil = now + reused };
                _entries[url] = revalidated;
                return revalidated.Snapshot;
            }

            // Redirects aren't followed: a 3xx is a failure like any other non-success status.
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("The snapshot returned an unsuccessful status.", null, response.StatusCode);
            if (response.Content.Headers.ContentType?.MediaType is not { } declared
                || !declared.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The snapshot isn't an image.");
            var received = CachePolicy.Read(response, now) ?? CachePolicy.Default;
            if (received.Reuse(response, now) is not { } reuse)
                return Fail(url, "no-store");

            var bytes = await BoundedContent.ReadAsync(response.Content, MaxImageBytes, timeout.Token)
                ?? throw new InvalidDataException("The snapshot exceeds the size limit.");
            var contentType = ImageSignature.Sniff(bytes)
                ?? throw new InvalidDataException("The snapshot isn't a supported raster format.");
            return Store(url, new CachedImage(bytes, contentType), response, received, now + reuse, previous);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            return Fail(url, ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
        }
        finally
        {
            if (admitted)
                _downloads.Release();
            _inFlight.TryRemove(url, out _);
        }
    }

    private TrafficSnapshot Store(string url, CachedImage image, HttpResponseMessage response, CachePolicy policy,
        DateTimeOffset freshUntil, Entry? replaced)
    {
        var key = Guid.NewGuid();
        Keep(key, image);
        if (!_images.TryGetValue(key, out _))
            return Fail(url, "cache full");

        // The replaced snapshot stays readable for a full lifetime from now, for pages that rendered it.
        if (replaced is not null)
            Renew(replaced.Key);
        var entry = new Entry(key, response.Content.Headers.LastModified, response.Headers.ETag, policy, freshUntil);
        _entries[url] = entry;
        _failures.TryRemove(url, out _);
        return entry.Snapshot;
    }

    /// <summary>Restarts the retention of the cached bytes for <paramref name="key"/>, returning false when they're gone.</summary>
    private bool Renew(Guid key)
    {
        if (!_images.TryGetValue(key, out CachedImage? image) || image is null)
            return false;
        Keep(key, image);
        return _images.TryGetValue(key, out _);
    }

    private void Keep(Guid key, CachedImage image) => _images.Set(key, image, new MemoryCacheEntryOptions
    {
        Size = image.Bytes.Length,
        AbsoluteExpirationRelativeToNow = ImageLifetime,
    });

    private TrafficSnapshot Fail(string url, string reason, HttpStatusCode? status = null)
    {
        _logger.LogWarning("WSDOT snapshot fetch failed ({FailureType}, status {Status}).", reason, status);
        _failures[url] = _clock.GetUtcNow();
        _entries.TryRemove(url, out _);
        return TrafficSnapshot.Unavailable;
    }

    /// <summary>The snapshot transport: no cookies, proxy or redirects, and only public destinations.</summary>
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        AutomaticDecompression = DecompressionMethods.None,
        MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = (context, ct) => PublicDestinationPolicy.ConnectAsync(context.DnsEndPoint, ct),
    };

    public void Dispose()
    {
        _images.Dispose();
        _downloads.Dispose();
    }

    /// <summary>
    /// A response's caching directives. <paramref name="Lifetime"/> is the upstream freshness lifetime from <c>max-age</c> or
    /// <c>Expires</c>, or null when the response gave none.
    /// </summary>
    internal sealed record CachePolicy(bool NoStore, bool NoCache, TimeSpan? Lifetime)
    {
        public static CachePolicy Default { get; } = new(false, false, null);

        /// <summary>The directives <paramref name="response"/> sends, or null when it sends no caching headers.</summary>
        public static CachePolicy? Read(HttpResponseMessage response, DateTimeOffset now)
        {
            var cacheControl = response.Headers.CacheControl;
            var pragmaNoCache = response.Headers.Pragma.Any(pragma =>
                string.Equals(pragma.Name, "no-cache", StringComparison.OrdinalIgnoreCase));
            var expires = response.Content.Headers.Expires;
            if (cacheControl is null && !pragmaNoCache && expires is null)
                return null;

            return new(cacheControl is { NoStore: true }, cacheControl is { NoCache: true } || (cacheControl is null && pragmaNoCache),
                cacheControl?.MaxAge ?? (expires is { } at ? at - (response.Headers.Date ?? now) : null));
        }

        /// <summary>
        /// How long <paramref name="response"/>'s snapshot may be reused before revalidating: at most <see cref="MaxReuse"/>,
        /// less when the upstream lifetime minus the response's age is shorter, and zero for <c>no-cache</c>. Null when
        /// <c>no-store</c> forbids storing it.
        /// </summary>
        public TimeSpan? Reuse(HttpResponseMessage response, DateTimeOffset now)
        {
            if (NoStore)
                return null;
            if (NoCache)
                return TimeSpan.Zero;
            if (Lifetime is not { } lifetime)
                return MaxReuse;

            var apparentAge = response.Headers.Date is { } date ? now - date : TimeSpan.Zero;
            var age = response.Headers.Age is { } reported && reported > apparentAge ? reported : apparentAge;
            var remaining = lifetime - (age > TimeSpan.Zero ? age : TimeSpan.Zero);
            return remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining < MaxReuse ? remaining : MaxReuse;
        }
    }

    private sealed record Entry(Guid Key, DateTimeOffset? LastModified, EntityTagHeaderValue? ETag, CachePolicy Policy,
        DateTimeOffset FreshUntil)
    {
        public TrafficSnapshot Snapshot => new(TrafficSnapshotState.Available, $"{RoutePrefix}/{Key:D}", LastModified);
    }

    private sealed class CacheClock(TimeProvider clock) : ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }
}

/// <summary>Serves <see cref="WsdotSnapshotCache"/>'s validated snapshots from <see cref="WsdotSnapshotCache.RoutePrefix"/>.</summary>
internal sealed class WsdotSnapshotImages(WsdotSnapshotCache cache) : ICachedImageReader
{
    public string RoutePrefix => WsdotSnapshotCache.RoutePrefix;

    public CachedImage? Read(Guid key) => cache.Read(key);
}

/// <summary>Reads snapshots for the owner's saved and nearby WSDOT cameras, resolving each image from the catalog.</summary>
internal sealed class WsdotSnapshotReader(WsdotCameraCatalog catalog, WsdotSnapshotCache cache) : ITrafficSnapshotReader
{
    internal static TrafficImageCredit ImageCredit { get; } =
        new("Camera image provided by WSDOT", new("https://wsdot.com/travel/real-time/traffic-cameras.aspx"));

    public IntegrationProvider Provider => WsdotCameraCatalog.Registration;

    public TrafficImageCredit Credit => ImageCredit;

    public async Task<TrafficSnapshot> ReadAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        if (user.Features.Get<ITrafficCameras>() is not { } cameras
            || !await IsActiveAsync(cameras))
            return TrafficSnapshot.Unavailable;

        return await ReadCatalogImageAsync(cameraId, () => IsActiveAsync(cameras), ct);

        async Task<bool> IsActiveAsync(ITrafficCameras owned) => (await owned.ListAsync(ct)).Any(camera =>
            camera.Source == Provider.Id && camera.CameraId == cameraId && !camera.ResumeRequired);
    }

    /// <summary>Reads any camera the catalog lists, for the Traffic module's nearby cameras; the image host is still fixed.</summary>
    public async Task<TrafficSnapshot> ReadListedAsync(ITayOsUser user, string cameraId, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        return await ReadCatalogImageAsync(cameraId, null, ct);
    }

    private async Task<TrafficSnapshot> ReadCatalogImageAsync(string cameraId, Func<Task<bool>>? stillAllowed, CancellationToken ct)
    {
        WsdotCamera? listed;
        try
        {
            listed = await catalog.FindCameraAsync(cameraId, ct);
        }
        catch (TrafficCatalogUnavailableException)
        {
            return TrafficSnapshot.Unavailable;
        }
        if (listed is null)
            return TrafficSnapshot.NotListed;
        if (stillAllowed is not null && !await stillAllowed())
            return TrafficSnapshot.Unavailable;

        return await cache.ReadAsync(listed.Image, ct);
    }
}
