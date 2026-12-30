using Microsoft.Extensions.Options;
using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;

namespace TayOs.News;

internal sealed class NewsRequestCredential : IFeedCredential
{
    internal const string ReflectedResponse = "The publisher reflected credential data in the response.";

    private readonly string _origin;
    private readonly NewsCredentialInput _input;
    private readonly string _parameter;
    private readonly Func<CancellationToken, Task<bool>>? _isCurrent;

    internal NewsRequestCredential(string origin, NewsCredentialInput input, Func<CancellationToken, Task<bool>>? isCurrent = null)
    {
        _origin = origin;
        _input = input;
        _parameter = input.Scheme == NewsCredentialScheme.Basic
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes($"{input.Username}:{input.Secret}")) : input.Secret;
        _isCurrent = isCurrent;
    }

    internal string Origin => _origin;

    internal Task<bool> IsCurrentAsync(CancellationToken ct) => _isCurrent?.Invoke(ct) ?? Task.FromResult(true);

    internal bool Matches(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.GetLeftPart(UriPartial.Authority) == _origin;

    /// <summary>Attaches the credential to a request for its origin. Returns whether anything was attached.</summary>
    internal bool Apply(HttpRequestMessage request, Uri uri)
    {
        if (!Matches(uri))
        {
            return false;
        }
        request.Headers.Authorization = new AuthenticationHeaderValue(_input.Scheme.ToString(), _parameter);
        return true;
    }

    private IEnumerable<string> Secrets => [_parameter, _input.Secret];

    private bool IsReflected(string value) => value.Contains(_parameter, StringComparison.Ordinal)
        || (_input.Secret.Length >= 8 && value.Contains(_input.Secret, StringComparison.Ordinal));

    internal bool IsInUrl(Uri uri)
    {
        var decoded = Uri.UnescapeDataString(uri.AbsoluteUri);
        return Secrets.Any(secret => decoded.Contains(secret, StringComparison.Ordinal));
    }

    internal static bool ContainsSecretInUrl(Uri uri, string secret) =>
        Uri.UnescapeDataString(uri.AbsoluteUri).Contains(secret, StringComparison.Ordinal);

    internal void CheckParsedText(string text)
    {
        if (IsReflected(text) || text.Equals(_input.Secret, StringComparison.Ordinal))
        {
            throw new FeedInputException(ReflectedResponse);
        }
    }

    internal void CheckRawBody(string body)
    {
        if (IsReflected(body))
        {
            throw new FeedInputException(ReflectedResponse);
        }
    }

    internal void CheckParsedLink(Uri link)
    {
        if (IsInUrl(link))
        {
            throw new FeedInputException(ReflectedResponse);
        }
    }

    void IFeedCredential.CheckParsedText(string text) => CheckParsedText(text);
    void IFeedCredential.CheckParsedLink(Uri link) => CheckParsedLink(link);
}

internal sealed class PublicHttpFetcher(HttpClient client, TimeProvider timeProvider, TimeSpan? minimumSpacing = null,
    InternalFeeds? internalFeeds = null, IEnumerable<FeedRobotsExemption>? robotsExemptions = null) : IDisposable
{
    private readonly FeedRobotsExemption[] _robotsExemptions = [.. robotsExemptions ?? []];
    internal const string HttpClientName = "news-public";
    internal const string Crawler = "TaylorOS";
    internal const int MaxBytes = FeedAddress.MaxDocumentBytes;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    internal const int MaxConcurrent = 4;
    private const int MaxRedirects = 3;
    private readonly SemaphoreSlim _requests = new(MaxConcurrent);
    private readonly MemoryCache _robots = new(new MemoryCacheOptions { SizeLimit = 128, Clock = new CacheClock(timeProvider) });
    private readonly MemoryCache _backoffs = new(new MemoryCacheOptions { SizeLimit = 512, Clock = new CacheClock(timeProvider) });
    // Fixed stripes bound state even for an arbitrary number of origins. Collisions only slow requests.
    private readonly OriginSlot[] _origins = Enumerable.Range(0, 128).Select(_ => new OriginSlot()).ToArray();
    private readonly TimeSpan _spacing = minimumSpacing ?? TimeSpan.FromSeconds(1);

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        AutomaticDecompression = DecompressionMethods.All,
        MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        // Resolve, check and dial the same IP. Never let the socket resolve the name again.
        ConnectCallback = (context, ct) => ConnectAsync(context.DnsEndPoint,
            (host, token) => new(Dns.GetHostAddressesAsync(host, token)), DialAsync, ct)
    };

    internal static Uri ParseUrl(string? value, bool fromOpml = false) => FeedAddress.Parse(value, fromOpml);

    internal Task<FeedResponse> FetchSubscriptionAsync(Guid ownerId, Uri uri, CancellationToken ct,
        FeedValidators? validators = null, NewsRequestCredential? credential = null,
        Func<CancellationToken, Task<bool>>? canRead = null) =>
        FetchAsync(uri, ct, validators, credential, ownerId, canRead);

    internal Task<FeedResponse> FetchAsync(Uri uri, CancellationToken ct, FeedValidators? validators = null,
        NewsRequestCredential? credential = null) => FetchAsync(uri, ct, validators, credential, null);

    private async Task<FeedResponse> FetchAsync(Uri uri, CancellationToken ct, FeedValidators? validators,
        NewsRequestCredential? credential, Guid? subscriptionOwner, Func<CancellationToken, Task<bool>>? canRead = null)
    {
        using var deadline = new CancellationTokenSource(Timeout, timeProvider);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var entered = false;
        try
        {
            await _requests.WaitAsync(request.Token);
            entered = true;
            uri = ParseUrl(uri.AbsoluteUri);
            var internalClient = subscriptionOwner is Guid ownerId ? internalFeeds?.Find(ownerId, uri) : null;
            if (internalClient is not null && credential is not null)
            {
                throw new FeedInputException("Configured internal feeds do not support publisher credentials.");
            }
            if (credential is not null && !credential.Matches(uri))
            {
                throw new FeedInputException("The requested URL does not match the saved HTTPS origin.");
            }
            if (credential?.IsInUrl(uri) == true)
            {
                throw new FeedInputException("Credential data cannot appear in the request URL.");
            }
            var response = await FetchCoreAsync(uri, credential is null ? validators : null, robots: false, request.Token,
                credential, internalClient, canRead);
            return response with { FromInternalFeed = internalClient is not null };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FeedInputException("The feed request timed out.", transient: true);
        }
        catch (HttpRequestException ex) when (ex.InnerException is FeedInputException blocked)
        {
            throw blocked;
        }
        catch (HttpRequestException)
        {
            throw new FeedInputException("The feed server could not be reached or returned an invalid HTTP response.", transient: true);
        }
        catch (IOException)
        {
            throw new FeedInputException("The feed response could not be read.", transient: true);
        }
        finally
        {
            if (entered)
            {
                _requests.Release();
            }
        }
    }

    private async Task<FeedResponse> FetchCoreAsync(Uri uri, FeedValidators? validators, bool robots, CancellationToken ct,
        NewsRequestCredential? credential = null, HttpClient? internalClient = null,
        Func<CancellationToken, Task<bool>>? canRead = null)
    {
        var canonical = uri;
        var permanent = true;
        var authorization = credential;
        for (var redirects = 0; ; redirects++)
        {
            var origin = uri.GetLeftPart(UriPartial.Authority);
            var backoffKey = (origin, internalClient);
            var slot = _origins[(int)((uint)StringComparer.Ordinal.GetHashCode(origin) % (uint)_origins.Length)];
            // Checked per hop, so a redirect off an exempt address checks robots.txt again.
            var policy = robots || internalClient is not null || _robotsExemptions.Any(exemption => exemption.Matches(uri))
                ? RobotsPolicy.AllowAll : await GetRobotsAsync(uri, origin, slot, ct, canRead);
            if (!policy.Allows(uri.PathAndQuery))
            {
                throw new FeedInputException("The publisher's robots.txt disallows this URL.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd($"{Crawler}/1.0");
            var authenticated = authorization?.Apply(request, uri) == true;
            // Validators describe only the URL that served the representation, not a redirect hop.
            if (validators is not null && string.Equals(uri.AbsoluteUri, validators.Url, StringComparison.Ordinal))
            {
                if (EntityTagHeaderValue.TryParse(validators.ETag, out var tag) && tag != EntityTagHeaderValue.Any)
                {
                    request.Headers.IfNoneMatch.Add(tag);
                }
                request.Headers.IfModifiedSince = validators.LastModified;
            }

            await slot.WaitForTurnAsync(Max(_spacing, policy.Delay), timeProvider, ct);
            if (_backoffs.TryGetValue(backoffKey, out _))
            {
                throw new FeedInputException("The publisher requested a pause before more requests.", transient: true);
            }
            if (credential is not null && !await credential.IsCurrentAsync(ct))
            {
                throw new FeedInputException("The saved access changed before fetching could finish.");
            }
            if (canRead is not null && !await canRead(ct))
                throw new FeedInputException("This source is no longer active.");
            ct.ThrowIfCancellationRequested();
            using var response = await (internalClient ?? client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 429 or 503 && response.Headers.RetryAfter is { } retry)
            {
                var now = timeProvider.GetUtcNow();
                var delay = retry.Delta ?? retry.Date - now ?? TimeSpan.Zero;
                if (delay > TimeSpan.Zero)
                {
                    var until = delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
                    _backoffs.Set(backoffKey, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = until });
                }
            }
            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                if (internalClient is not null)
                {
                    throw new FeedInputException("Configured internal feeds cannot redirect. Configure the final feed URL.");
                }
                if (redirects == MaxRedirects)
                {
                    throw new FeedInputException("The feed URL has too many redirects.");
                }

                if (response.Headers.Location is not Uri location || !Uri.TryCreate(uri, location, out var target))
                {
                    throw new FeedInputException("The feed returned an invalid redirect.");
                }

                if (credential?.IsInUrl(target) == true)
                {
                    throw new FeedInputException("The publisher reflected credential data in a redirect.");
                }

                uri = ParseUrl(target.AbsoluteUri);
                if (credential is not null && uri.Scheme != Uri.UriSchemeHttps)
                {
                    throw new FeedInputException("Authenticated fetching cannot redirect to HTTP.");
                }
                if (authorization?.Matches(uri) != true)
                {
                    authorization = null; // Never reattach on a later hop, even if it returns to the original origin.
                }
                permanent &= status is 301 or 308;
                if (permanent)
                {
                    canonical = uri;
                }
                continue;
            }

            var responseValidators = new FeedValidators(uri.AbsoluteUri,
                credential is null ? response.Headers.ETag?.ToString() : null,
                credential is null ? response.Content.Headers.LastModified : null);
            if (response.StatusCode == HttpStatusCode.NotModified
                && (request.Headers.IfNoneMatch.Count != 0 || request.Headers.IfModifiedSince is not null))
            {
                return new FeedResponse(canonical, uri, [], null, responseValidators with
                {
                    ETag = responseValidators.ETag ?? validators!.ETag,
                    LastModified = responseValidators.LastModified ?? validators!.LastModified
                }, NotModified: true);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new FeedInputException($"The feed server returned HTTP {status}.",
                    transient: status is 408 or 429 or >= 500, status: status);
            }

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength > MaxBytes)
            {
                throw new FeedInputException("The feed response exceeds 1 MiB.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            byte[] body;
            try
            {
                body = await ReadBoundedAsync(stream, "The feed response exceeds 1 MiB.", ct, contentLength: contentLength);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                // Content decoding runs during the read: gzip/deflate throw InvalidDataException,
                // Brotli throws InvalidOperationException.
                throw new FeedInputException("The feed response could not be decompressed.");
            }

            if (credential is not null)
            {
                credential.CheckRawBody(ArticleReader.Decode(body, response.Content.Headers.ContentType?.CharSet));
            }

            return new FeedResponse(canonical, uri, body, response.Content.Headers.ContentType?.CharSet, responseValidators,
                MediaType: response.Content.Headers.ContentType?.MediaType,
                Partial: response.StatusCode == HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not null,
                Authenticated: authenticated);
        }
    }

    private async Task<RobotsPolicy> GetRobotsAsync(Uri uri, string origin, OriginSlot slot, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? canRead)
    {
        if (_robots.TryGetValue(origin, out RobotsPolicy? cached))
        {
            return cached!;
        }

        await slot.RobotsLock.WaitAsync(ct);
        try
        {
            if (_robots.TryGetValue(origin, out cached))
            {
                return cached!;
            }

            RobotsPolicy policy;
            try
            {
                var response = await FetchCoreAsync(new Uri(uri, "/robots.txt"), null, robots: true, ct, canRead: canRead);
                if (response.Partial)
                {
                    throw new FeedInputException("The publisher returned an incomplete robots.txt.");
                }
                policy = RobotsPolicy.Parse(response.Body);
            }
            catch (FeedInputException ex) when (ex.Status is 404 or 410)
            {
                policy = RobotsPolicy.AllowAll;
            }
            catch (FeedInputException ex) when (ex.Status is not null)
            {
                throw new FeedInputException($"The publisher's crawl policy could not be checked (HTTP {ex.Status}).", ex.IsTransient);
            }

            return _robots.Set(origin, policy, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1)
            });
        }
        finally
        {
            slot.RobotsLock.Release();
        }
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

    private sealed class CacheClock(TimeProvider timeProvider) : ISystemClock
    {
        public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
    }

    private sealed class OriginSlot : IDisposable
    {
        internal SemaphoreSlim RobotsLock { get; } = new(1);
        private readonly object _gate = new();
        private long? _lastStart;

        internal async Task WaitForTurnAsync(TimeSpan spacing, TimeProvider timeProvider, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                TimeSpan wait;
                lock (_gate)
                {
                    var now = timeProvider.GetTimestamp();
                    wait = _lastStart is long previous ? spacing - timeProvider.GetElapsedTime(previous, now) : TimeSpan.Zero;
                    if (wait <= TimeSpan.Zero)
                    {
                        _lastStart = now;
                        return;
                    }
                }
                await Task.Delay(wait > Timeout ? Timeout : wait, timeProvider, ct);
            }
        }

        public void Dispose() => RobotsLock.Dispose();
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, string tooLarge, CancellationToken ct,
        int maxBytes = MaxBytes, long? contentLength = null)
    {
        if (contentLength > maxBytes)
        {
            throw new FeedInputException(tooLarge);
        }

        var prefix = contentLength is > 0 ? new byte[(int)contentLength.Value] : [];
        if (prefix.Length != 0)
        {
            var read = await stream.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, ct);
            if (read < prefix.Length)
            {
                return prefix.AsSpan(0, read).ToArray();
            }
        }

        const int segmentSize = 8192;
        List<byte[]>? segments = null;
        byte[]? buffer = null;
        var total = prefix.Length;
        var count = 0;
        try
        {
            while (total < maxBytes)
            {
                buffer = ArrayPool<byte>.Shared.Rent(segmentSize);
                var length = Math.Min(segmentSize, maxBytes - total);
                count = await stream.ReadAtLeastAsync(buffer.AsMemory(0, length), length, throwOnEndOfStream: false, ct);
                total += count;
                if (count < segmentSize)
                {
                    break;
                }

                (segments ??= []).Add(buffer);
                buffer = null;
                count = 0;
            }

            // At the limit, probe for overflow without adding the extra byte to the body.
            if (total == maxBytes)
            {
                buffer ??= ArrayPool<byte>.Shared.Rent(segmentSize);
                if (await stream.ReadAsync(buffer.AsMemory(count, 1), ct) != 0)
                {
                    throw new FeedInputException(tooLarge);
                }
            }

            if (total == prefix.Length)
            {
                return prefix;
            }

            var result = new byte[total];
            prefix.CopyTo(result, 0);
            var offset = prefix.Length;
            if (segments is not null)
            {
                foreach (var segment in segments)
                {
                    segment.AsSpan(0, segmentSize).CopyTo(result.AsSpan(offset));
                    offset += segmentSize;
                }
            }
            buffer.AsSpan(0, count).CopyTo(result.AsSpan(offset));
            return result;
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
            if (segments is not null)
            {
                foreach (var segment in segments)
                {
                    ArrayPool<byte>.Shared.Return(segment, clearArray: true);
                }
            }
        }
    }

    internal static async ValueTask<Stream> ConnectAsync(DnsEndPoint destination,
        Func<string, CancellationToken, ValueTask<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> dial, CancellationToken ct)
    {
        try
        {
            return await PublicDestinationPolicy.ConnectAsync(destination, resolve, dial, ct);
        }
        catch (DestinationBlockedException ex)
        {
            throw new FeedInputException(ex.Message);
        }
    }

    private static ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct) =>
        PublicDestinationPolicy.DialAsync(endpoint, ct);

    internal static bool IsPublic(IPAddress address) => PublicDestinationPolicy.IsPublic(address);

    public void Dispose()
    {
        client.Dispose();
        _requests.Dispose();
        _robots.Dispose();
        _backoffs.Dispose();
        foreach (var slot in _origins)
        {
            slot.Dispose();
        }
    }
}

internal static class NewsFetchingExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers what news refresh and the News pane both use to fetch feeds and articles: the safe public HTTP
        /// fetcher, its per-owner internal feed routes and fetch cancellation.
        /// </summary>
        internal IServiceCollection AddNewsFetching()
        {
            if (services.Any(d => d.ServiceType == typeof(NewsFetchingRegistration)))
            {
                return services;
            }

            services.AddSingleton<NewsFetchingRegistration>();
            services.TryAddSingleton<NewsFetchCancellation>();
            services.AddOptions<InternalFeedsOptions>().BindConfiguration("News")
                .Validate(InternalFeeds.IsValid, "News:InternalFeeds requires an owner ID, a unique feed hostname URL without a query, and a private LAN address.")
                .ValidateOnStart();
            services.TryAddSingleton<IInternalFeedDialer, PinnedEndpointDialer>();
            services.TryAddSingleton(sp => new InternalFeeds(sp.GetRequiredService<IOptions<InternalFeedsOptions>>().Value,
                sp.GetRequiredService<IInternalFeedDialer>()));
            services.AddHttpClient(PublicHttpFetcher.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(PublicHttpFetcher.CreateHandler)
                // The singleton fetcher holds this client; its sockets rotate via PooledConnectionLifetime.
                .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
                .RemoveAllLoggers();
            services.TryAddSingleton(sp => new PublicHttpFetcher(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(PublicHttpFetcher.HttpClientName),
                sp.GetRequiredService<TimeProvider>(), internalFeeds: sp.GetRequiredService<InternalFeeds>(),
                robotsExemptions: sp.GetServices<FeedRobotsExemption>()));
            return services;
        }
    }

    private sealed class NewsFetchingRegistration;
}
