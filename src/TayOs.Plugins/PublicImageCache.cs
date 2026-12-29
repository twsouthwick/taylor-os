using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Plugins;

/// <summary>
/// The limits for a <see cref="PublicImageCache"/>. <paramref name="Hosts"/> is the provider's image host allowlist and
/// <paramref name="RoutePrefix"/> is the <see cref="ICachedImageReader.RoutePrefix"/> its images are served from.
/// <paramref name="SourceName"/> names the provider in logs.
/// </summary>
public sealed record PublicImageCacheOptions(string SourceName, IReadOnlySet<string> Hosts, string RoutePrefix)
{
    public int MaxImageBytes { get; init; } = 2 * 1024 * 1024;
    public long MaxCacheBytes { get; init; } = 32 * 1024 * 1024;
    public int MaxConcurrentDownloads { get; init; } = 4;
    public TimeSpan FetchTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The longest a fetched image is reused before it's revalidated, even when upstream allows longer.</summary>
    public TimeSpan MaxReuse { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan FailureLifetime { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Identifies a provider's valid raster placeholder, which is treated as unavailable rather than stored.</summary>
    public Func<CachedImage, bool>? IsPlaceholder { get; init; }

    /// <summary>How long a replaced image stays readable by key, so a page that rendered it before a refresh still loads it.</summary>
    public TimeSpan ImageLifetime { get; init; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// A validated image in a <see cref="PublicImageCache"/>. <paramref name="Url"/> is the same-origin path that serves it and
/// <paramref name="LastModified"/> is the upstream <c>Last-Modified</c>, or null when it wasn't sent.
/// </summary>
public sealed record PublicImage(string Url, DateTimeOffset? LastModified);

/// <summary>
/// Fetches public, credential-free images from a provider's allowlisted hosts and keeps validated bytes in a bounded memory
/// cache under unguessable keys, shared across owners. An image is reused for at most
/// <see cref="PublicImageCacheOptions.MaxReuse"/>, or less when the response says so, and then revalidated with its
/// <c>ETag</c> and <c>Last-Modified</c>. A failure is remembered for <see cref="PublicImageCacheOptions.FailureLifetime"/>.
/// Fetch through a client whose primary handler is <see cref="CreateHandler"/>.
/// </summary>
public sealed class PublicImageCache : ICachedImageReader, IDisposable
{
    private readonly PublicImageCacheOptions _options;
    private readonly Func<HttpClient> _client;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly MemoryCache _images;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<PublicImage?>>> _inFlight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _downloads;

    public PublicImageCache(PublicImageCacheOptions options, Func<HttpClient> client, TimeProvider clock, ILogger logger)
    {
        if (!CachedImageReaderExtensions.IsValidRoutePrefix(options.RoutePrefix))
            throw new ArgumentException("The route prefix is invalid.", nameof(options));
        if (options.Hosts.Count == 0)
            throw new ArgumentException("List at least one image host.", nameof(options));
        (_options, _client, _clock, _logger) = (options, client, clock, logger);
        _images = new(new MemoryCacheOptions { SizeLimit = options.MaxCacheBytes, Clock = new CacheClock(clock) });
        _downloads = new(options.MaxConcurrentDownloads);
    }

    public string RoutePrefix => _options.RoutePrefix;

    /// <summary>The cached image for <paramref name="key"/>, or null when it's unknown or expired. Never fetches.</summary>
    public CachedImage? Read(Guid key) => _images.TryGetValue(key, out CachedImage? image) ? image : null;

    /// <summary>
    /// The current image at <paramref name="image"/>, reusing a fresh copy or revalidating a stale one, or null when it can't
    /// be shown. Only <see cref="IsApproved"/> URLs are fetched. A caller's cancellation stops its wait, not the bounded
    /// download.
    /// </summary>
    public async Task<PublicImage?> ReadAsync(Uri image, CancellationToken ct)
    {
        if (!IsApproved(image))
            return null;

        var url = image.AbsoluteUri;
        if (Failed(url))
            return null;
        if (Current(url) is { } current && _clock.GetUtcNow() < current.FreshUntil)
            return current.Image(RoutePrefix);

        var download = _inFlight.GetOrAdd(url, _ => new(() => DownloadAsync(url, image)));
        return await download.Value.WaitAsync(ct);
    }

    /// <summary>Whether <paramref name="image"/> is a credential-free HTTPS URL on the default port of an allowlisted host.</summary>
    public bool IsApproved(Uri image) =>
        image.IsAbsoluteUri && image.Scheme == Uri.UriSchemeHttps && image.IsDefaultPort && image.UserInfo.Length == 0
        && _options.Hosts.Any(host => string.Equals(image.IdnHost, host, StringComparison.OrdinalIgnoreCase));

    private bool Failed(string url) =>
        _failures.TryGetValue(url, out var failedAt) && _clock.GetUtcNow() - failedAt < _options.FailureLifetime;

    /// <summary>The entry for <paramref name="url"/> while its bytes are still cached.</summary>
    private Entry? Current(string url) =>
        _entries.TryGetValue(url, out var entry) && _images.TryGetValue(entry.Key, out _) ? entry : null;

    private async Task<PublicImage?> DownloadAsync(string url, Uri image)
    {
        // The deadline includes time spent queued behind other downloads.
        using var timeout = new CancellationTokenSource(_options.FetchTimeout, _clock);
        var admitted = false;
        try
        {
            await _downloads.WaitAsync(timeout.Token);
            admitted = true;
            var previous = Current(url);
            if (previous is not null && _clock.GetUtcNow() < previous.FreshUntil)
                return previous.Image(RoutePrefix);

            using var request = new HttpRequestMessage(HttpMethod.Get, image);
            request.Headers.Accept.ParseAdd("image/jpeg, image/png, image/gif, image/webp");
            if (previous?.ETag is { } etag)
                request.Headers.IfNoneMatch.Add(etag);
            if (previous?.LastModified is { } lastModified)
                request.Headers.IfModifiedSince = lastModified;

            var client = _client();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var now = _clock.GetUtcNow();
            if (response.StatusCode == HttpStatusCode.NotModified && previous is not null)
            {
                // A 304 without cache headers keeps the policy of the response it validated.
                var policy = CachePolicy.Read(response, now) ?? previous.Policy;
                if (policy.Reuse(response, now, _options.MaxReuse) is not { } reused)
                    return Fail(url, "no-store");
                if (!Renew(previous.Key))
                    return Fail(url, "cache full");
                var revalidated = previous with { Policy = policy, FreshUntil = now + reused };
                _entries[url] = revalidated;
                return revalidated.Image(RoutePrefix);
            }

            // Redirects aren't followed: a 3xx is a failure like any other non-success status.
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("The image returned an unsuccessful status.", null, response.StatusCode);
            if (response.Content.Headers.ContentType?.MediaType is not { } declared
                || !declared.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The response isn't an image.");
            var received = CachePolicy.Read(response, now) ?? CachePolicy.Default;
            if (received.Reuse(response, now, _options.MaxReuse) is not { } reuse)
                return Fail(url, "no-store");

            var bytes = await BoundedContent.ReadAsync(response.Content, _options.MaxImageBytes, timeout.Token)
                ?? throw new InvalidDataException("The image exceeds the size limit.");
            var contentType = ImageSignature.Sniff(bytes)
                ?? throw new InvalidDataException("The image isn't a supported raster format.");
            var cached = new CachedImage(bytes, contentType);
            if (_options.IsPlaceholder?.Invoke(cached) == true)
                return Fail(url, "placeholder");
            return Store(url, cached, response, received, now + reuse, previous);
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

    private PublicImage? Store(string url, CachedImage image, HttpResponseMessage response, CachePolicy policy,
        DateTimeOffset freshUntil, Entry? replaced)
    {
        var key = Guid.NewGuid();
        Keep(key, image);
        if (!_images.TryGetValue(key, out _))
            return Fail(url, "cache full");

        // The replaced image stays readable for a full lifetime from now, for pages that rendered it.
        if (replaced is not null)
            Renew(replaced.Key);
        var entry = new Entry(key, response.Content.Headers.LastModified, response.Headers.ETag, policy, freshUntil);
        _entries[url] = entry;
        _failures.TryRemove(url, out _);
        return entry.Image(RoutePrefix);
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
        AbsoluteExpirationRelativeToNow = _options.ImageLifetime,
    });

    private PublicImage? Fail(string url, string reason, HttpStatusCode? status = null)
    {
        _logger.LogWarning("{Source} image fetch failed ({FailureType}, status {Status}).", _options.SourceName, reason, status);
        _failures[url] = _clock.GetUtcNow();
        _entries.TryRemove(url, out _);
        return null;
    }

    /// <summary>The image transport: no cookies, proxy or redirects, and only public destinations.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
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
    private sealed record CachePolicy(bool NoStore, bool NoCache, TimeSpan? Lifetime)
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
        /// How long <paramref name="response"/>'s image may be reused before revalidating: at most <paramref name="maxReuse"/>,
        /// less when the upstream lifetime minus the response's age is shorter, and zero for <c>no-cache</c>. Null when
        /// <c>no-store</c> forbids storing it.
        /// </summary>
        public TimeSpan? Reuse(HttpResponseMessage response, DateTimeOffset now, TimeSpan maxReuse)
        {
            if (NoStore)
                return null;
            if (NoCache)
                return TimeSpan.Zero;
            if (Lifetime is not { } lifetime)
                return maxReuse;

            var apparentAge = response.Headers.Date is { } date ? now - date : TimeSpan.Zero;
            var age = response.Headers.Age is { } reported && reported > apparentAge ? reported : apparentAge;
            var remaining = lifetime - (age > TimeSpan.Zero ? age : TimeSpan.Zero);
            return remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining < maxReuse ? remaining : maxReuse;
        }
    }

    private sealed record Entry(Guid Key, DateTimeOffset? LastModified, EntityTagHeaderValue? ETag, CachePolicy Policy,
        DateTimeOffset FreshUntil)
    {
        public PublicImage Image(string routePrefix) => new($"{routePrefix}/{Key:D}", LastModified);
    }

    private sealed class CacheClock(TimeProvider clock) : ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }
}
