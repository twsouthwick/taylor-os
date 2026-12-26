using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using TayOs.Cards;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>
/// Fetches card images that <see cref="CardImagePolicy"/> approves and keeps validated bytes in a bounded memory cache
/// under unguessable, owner-bound keys, so the dashboard serves them from <see cref="ICardImageStore.RoutePrefix"/>.
/// </summary>
internal sealed class CardImageCache : IDisposable
{
    internal const string HttpClientName = "card-images";
    internal const int MaxImageBytes = 5 * 1024 * 1024;
    internal const long MaxCacheBytes = 64 * 1024 * 1024;
    internal const int MaxPendingDownloads = 32;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(1);
    internal static readonly TimeSpan FailureLifetime = TimeSpan.FromMinutes(1);
    private const int MaxConcurrentDownloads = 4;

    private readonly HttpClient _client;
    private readonly CardImagePolicy _policy;
    private readonly TimeProvider _clock;
    private readonly ILogger<CardImageCache> _logger;
    private readonly MemoryCache _images;
    private readonly MemoryCache _failures;
    private readonly ConcurrentDictionary<string, Guid> _sources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _inFlight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _downloads = new(MaxConcurrentDownloads);

    public CardImageCache(HttpClient client, CardImagePolicy policy, TimeProvider clock, ILogger<CardImageCache> logger)
    {
        (_client, _policy, _clock, _logger) = (client, policy, clock, logger);
        _images = new(new MemoryCacheOptions { SizeLimit = MaxCacheBytes, Clock = new CacheClock(clock) });
        _failures = new(new MemoryCacheOptions { SizeLimit = 1024, Clock = new CacheClock(clock) });
    }

    /// <summary>
    /// The same-origin URL of <paramref name="source"/>'s image for <paramref name="owner"/>, fetching it on a miss, or
    /// <see langword="null"/> when it's blocked, ineligible, can't be fetched or the download queue is full.
    /// </summary>
    internal async ValueTask<string?> LoadAsync(Guid owner, Uri source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_policy.Resolve(source) is not { } address)
            return null;

        // Keys and cached bytes are bound to the owner, so a signed or owner-specific source never crosses owners.
        var entry = $"{owner:N} {address.AbsoluteUri}";
        if (Find(entry) is { } cached)
            return cached;
        if (_failures.TryGetValue(entry, out _))
            return null;
        if (_inFlight.Count >= MaxPendingDownloads && !_inFlight.ContainsKey(entry))
        {
            _logger.LogWarning("Card image download queue is full.");
            return null;
        }

        // One shared download per owner and address. A caller's cancellation stops its wait, not the bounded download.
        var download = _inFlight.GetOrAdd(entry, e => new(() => DownloadAsync(e, owner, address)));
        return await download.Value.WaitAsync(ct);
    }

    /// <summary>
    /// The cached image for <paramref name="key"/> when <paramref name="owner"/> loaded it, or <see langword="null"/>
    /// when it's unknown, expired or another owner's. Never fetches.
    /// </summary>
    internal CachedImage? Read(Guid key, Guid owner) =>
        _images.TryGetValue(key, out CachedImage? image) && image?.Owner == owner ? image : null;

    private string? Find(string entry) =>
        _sources.TryGetValue(entry, out var key) && _images.TryGetValue(key, out CachedImage? _) ? Url(key) : null;

    private static string Url(Guid key) => $"{ICardImageStore.RoutePrefix}/{key:D}";

    private async Task<string?> DownloadAsync(string entry, Guid owner, Uri address)
    {
        // The deadline includes time spent queued behind other downloads.
        using var timeout = new CancellationTokenSource(Timeout, _clock);
        var admitted = false;
        try
        {
            await _downloads.WaitAsync(timeout.Token);
            admitted = true;
            timeout.Token.ThrowIfCancellationRequested();
            if (Find(entry) is { } filled)
                return filled;

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Accept.ParseAdd("image/png, image/jpeg, image/gif, image/webp");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            // Redirects aren't followed: a 3xx is a failure like any other non-success status.
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("The image source returned an unsuccessful status.", null, response.StatusCode);
            if (response.Content.Headers.ContentType?.MediaType is not { } declared
                || !declared.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The image source didn't return an image.");
            if (Lifetime(response, _clock.GetUtcNow()) is not { } lifetime)
            {
                Fail(entry);
                return null;
            }

            var bytes = await BoundedContent.ReadAsync(response.Content, MaxImageBytes, timeout.Token)
                ?? throw new InvalidDataException("The image exceeds the size limit.");
            var contentType = Sniff(bytes) ?? throw new InvalidDataException("The image isn't a supported raster format.");
            return Store(entry, new CachedImage(owner, bytes, contentType), lifetime);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            _logger.LogWarning("Card image fetch failed ({FailureType}, status {Status}).",
                ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
            Fail(entry);
            return null;
        }
        finally
        {
            if (admitted)
                _downloads.Release();
            _inFlight.TryRemove(entry, out _);
        }
    }

    private string? Store(string entry, CachedImage image, TimeSpan lifetime)
    {
        var key = Guid.NewGuid();
        var options = new MemoryCacheEntryOptions { Size = image.Bytes.Length, AbsoluteExpirationRelativeToNow = lifetime };
        // An older entry's eviction must not remove the lookup for a refreshed image.
        options.RegisterPostEvictionCallback((_, _, _, _) => _sources.TryRemove(new(entry, key)));
        _sources[entry] = key;
        _images.Set(key, image, options);
        if (Find(entry) is { } url)
            return url;

        _logger.LogWarning("Card image cache is full.");
        return null;
    }

    private void Fail(string entry) =>
        _failures.Set(entry, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = FailureLifetime });

    /// <summary>
    /// How long the source lets the image be reused without revalidation, at most <see cref="MaxLifetime"/>, or
    /// <see langword="null"/> when it forbids storing it or requires revalidation.
    /// </summary>
    internal static TimeSpan? Lifetime(HttpResponseMessage response, DateTimeOffset now)
    {
        var cacheControl = response.Headers.CacheControl;
        if (cacheControl is { NoStore: true } or { NoCache: true })
            return null;
        if (response.Headers.Pragma.Any(pragma => string.Equals(pragma.Name, "no-cache", StringComparison.OrdinalIgnoreCase))
            && cacheControl is null)
            return null;

        var fresh = cacheControl?.MaxAge
            ?? (response.Content.Headers.Expires is { } expires ? expires - (response.Headers.Date ?? now) : MaxLifetime);
        return fresh <= TimeSpan.Zero ? null : fresh < MaxLifetime ? fresh : MaxLifetime;
    }

    /// <summary>The media type of a PNG, JPEG, GIF or WebP image from its signature. SVG and other formats are rejected.</summary>
    internal static string? Sniff(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => "image/png",
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x47, 0x49, 0x46, 0x38, 0x37 or 0x39, 0x61, ..] => "image/gif",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "image/webp",
        _ => null,
    };

    /// <summary>
    /// The transport for card images: no cookies, proxy or redirects, and only public destinations. The operator's
    /// configured image proxy may be on a private network.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler(Uri? trustedProxy) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        AutomaticDecompression = DecompressionMethods.All,
        MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = (context, ct) => IsTrustedProxy(context.DnsEndPoint, trustedProxy)
            ? ConnectAnyAsync(context.DnsEndPoint, ct)
            : PublicDestinationPolicy.ConnectAsync(context.DnsEndPoint, ct),
    };

    private static bool IsTrustedProxy(DnsEndPoint destination, Uri? proxy) =>
        proxy is not null && destination.Port == proxy.Port
        && string.Equals(destination.Host, proxy.IdnHost, StringComparison.OrdinalIgnoreCase);

    private static async ValueTask<Stream> ConnectAnyAsync(DnsEndPoint destination, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(destination.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(destination.Host, ct);
        Exception? lastError = null;
        foreach (var address in addresses)
        {
            try
            {
                return await PublicDestinationPolicy.DialAsync(new IPEndPoint(address, destination.Port), ct);
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                lastError = ex;
            }
        }
        throw lastError ?? new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
    }

    public void Dispose()
    {
        _images.Dispose();
        _failures.Dispose();
        _downloads.Dispose();
    }

    internal sealed record CachedImage(Guid Owner, byte[] Bytes, string ContentType);

    /// <summary>The signed-in owner's view of the cache.</summary>
    private sealed class OwnerImages(CardImageCache cache, Guid owner) : ICardImageStore
    {
        public ValueTask<string?> LoadAsync(Uri source, CancellationToken ct) => cache.LoadAsync(owner, source, ct);
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.Services.GetService<CardImageCache>() is { } cache)
                context.Host.Features.Set<ICardImageStore>(new OwnerImages(cache, context.Host.Id));
            return next();
        }
    }

    private sealed class CacheClock(TimeProvider clock) : ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }
}
