using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;

namespace TayOs.Services.News;

internal sealed record FeedResponse(Uri CanonicalUrl, Uri FinalUrl, byte[] Body, string? Charset,
    FeedValidators Validators, bool NotModified = false, string? MediaType = null, bool Partial = false,
    bool Authenticated = false);

internal sealed class NewsRequestCredential(string origin, NewsCredentialInput input, Func<CancellationToken, Task<bool>>? isCurrent = null)
{
    internal const string ReflectedResponse = "The publisher reflected credential data in the response.";

    private readonly string _parameter = input.Scheme == NewsCredentialScheme.Basic
        ? Convert.ToBase64String(Encoding.UTF8.GetBytes($"{input.Username}:{input.Secret}")) : input.Secret;

    internal string Origin => origin;

    internal Task<bool> IsCurrentAsync(CancellationToken ct) => isCurrent?.Invoke(ct) ?? Task.FromResult(true);

    internal AuthenticationHeaderValue? For(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.GetLeftPart(UriPartial.Authority) == origin
            ? new AuthenticationHeaderValue(input.Scheme.ToString(), _parameter) : null;

    private bool IsReflected(string value) =>
        value.Contains(_parameter, StringComparison.Ordinal)
        || (input.Secret.Length >= 8 && value.Contains(input.Secret, StringComparison.Ordinal));

    internal bool IsInUrl(Uri uri)
    {
        var decoded = Uri.UnescapeDataString(uri.AbsoluteUri);
        return decoded.Contains(input.Secret, StringComparison.Ordinal) || decoded.Contains(_parameter, StringComparison.Ordinal);
    }

    internal static bool ContainsSecretInUrl(Uri uri, string secret) =>
        Uri.UnescapeDataString(uri.AbsoluteUri).Contains(secret, StringComparison.Ordinal);

    internal void CheckParsedText(string text)
    {
        if (IsReflected(text) || text.Equals(input.Secret, StringComparison.Ordinal))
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
}

internal sealed class PublicHttpFetcher(HttpClient client, TimeProvider timeProvider, TimeSpan? minimumSpacing = null) : IDisposable
{
    internal const string Crawler = "TaylorOS";
    internal const int MaxBytes = 1024 * 1024;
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

    internal static Uri ParseUrl(string? value, bool fromOpml = false)
    {
        value = value?.Trim();
        if (value is not { Length: > 0 and <= 2048 } || value.Any(char.IsControl)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.Port == 0)
        {
            throw new FeedInputException("Enter a valid HTTP or HTTPS feed URL (up to 2,048 characters).");
        }

        if (uri.UserInfo.Length != 0 || (fromOpml && uri.Query.Length != 0))
        {
            throw new FeedInputException(fromOpml
                ? "OPML URLs with user information or query strings aren't imported; they may contain credentials."
                : "Feed URLs cannot contain user information.");
        }

        if (IPAddress.TryParse(uri.IdnHost, out var ip) && !IsPublic(ip))
        {
            throw new FeedInputException("Destination blocked: the address is not public.");
        }

        var host = uri.IdnHost.TrimEnd('.');
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw new FeedInputException("Enter a valid HTTP or HTTPS feed hostname.");
        }

        var normalized = new UriBuilder(uri) { Host = host, Fragment = "" }.Uri;
        if (normalized.AbsoluteUri.Length > 2048)
        {
            throw new FeedInputException("The normalized URL exceeds 2,048 characters.");
        }

        return normalized;
    }

    internal async Task<FeedResponse> FetchAsync(Uri uri, CancellationToken ct, FeedValidators? validators = null,
        NewsRequestCredential? credential = null)
    {
        using var deadline = new CancellationTokenSource(Timeout, timeProvider);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var entered = false;
        try
        {
            await _requests.WaitAsync(request.Token);
            entered = true;
            uri = ParseUrl(uri.AbsoluteUri);
            if (credential is not null && credential.For(uri) is null)
            {
                throw new FeedInputException("The requested URL does not match the saved HTTPS origin.");
            }
            if (credential?.IsInUrl(uri) == true)
            {
                throw new FeedInputException("Credential data cannot appear in the request URL.");
            }
            return await FetchCoreAsync(uri, credential is null ? validators : null, robots: false, request.Token, credential);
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
        NewsRequestCredential? credential = null)
    {
        var canonical = uri;
        var permanent = true;
        var authorization = credential;
        for (var redirects = 0; ; redirects++)
        {
            var origin = uri.GetLeftPart(UriPartial.Authority);
            var slot = _origins[(int)((uint)StringComparer.Ordinal.GetHashCode(origin) % (uint)_origins.Length)];
            var policy = robots ? RobotsPolicy.AllowAll : await GetRobotsAsync(uri, origin, slot, ct);
            if (!policy.Allows(uri.PathAndQuery))
            {
                throw new FeedInputException("The publisher's robots.txt disallows this URL.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd($"{Crawler}/1.0");
            request.Headers.Authorization = authorization?.For(uri);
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
            if (_backoffs.TryGetValue(origin, out _))
            {
                throw new FeedInputException("The publisher requested a pause before more requests.", transient: true);
            }
            if (credential is not null && !await credential.IsCurrentAsync(ct))
            {
                throw new FeedInputException("The saved access changed before fetching could finish.");
            }
            ct.ThrowIfCancellationRequested();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 429 or 503 && response.Headers.RetryAfter is { } retry)
            {
                var now = timeProvider.GetUtcNow();
                var delay = retry.Delta ?? retry.Date - now ?? TimeSpan.Zero;
                if (delay > TimeSpan.Zero)
                {
                    var until = delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
                    _backoffs.Set(origin, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = until });
                }
            }
            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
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
                if (authorization?.For(uri) is null)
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

            if (response.Content.Headers.ContentLength > MaxBytes)
            {
                throw new FeedInputException("The feed response exceeds 1 MiB.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            byte[] body;
            try
            {
                body = await ReadBoundedAsync(stream, "The feed response exceeds 1 MiB.", ct);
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
                Authenticated: request.Headers.Authorization is not null);
        }
    }

    private async Task<RobotsPolicy> GetRobotsAsync(Uri uri, string origin, OriginSlot slot, CancellationToken ct)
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
                var response = await FetchCoreAsync(new Uri(uri, "/robots.txt"), null, robots: true, ct);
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

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, string tooLarge, CancellationToken ct, int maxBytes = MaxBytes)
    {
        using var result = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int count;
            while ((count = await stream.ReadAsync(buffer.AsMemory(0,
                Math.Min(buffer.Length, maxBytes + 1 - (int)result.Length)), ct)) != 0)
            {
                if (result.Length + count > maxBytes)
                {
                    throw new FeedInputException(tooLarge);
                }
                result.Write(buffer, 0, count);
            }
            return result.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static async ValueTask<Stream> ConnectAsync(DnsEndPoint destination,
        Func<string, CancellationToken, ValueTask<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> dial, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(destination.Host, out var literal)
            ? [literal]
            : await resolve(destination.Host, ct);
        if (addresses.Any(address => !IsPublic(address)))
        {
            throw new FeedInputException("Destination blocked: the hostname resolves to a non-public address.");
        }

        SocketException? lastError = null;
        foreach (var address in addresses)
        {
            try
            {
                return await dial(new IPEndPoint(address, destination.Port), ct);
            }
            catch (SocketException ex)
            {
                lastError = ex;
            }
        }
        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out var length);
        var (a, b, c, d) = (bytes[0], bytes[1], bytes[2], bytes[3]);
        if (length == 4)
        {
            return a is not (0 or 10 or 127 or >= 224)
                && !(a == 100 && b is >= 64 and <= 127)
                && !(a == 169 && b == 254)
                && !(a == 172 && b is >= 16 and <= 31)
                && !(a == 192 && (b == 168 || (b == 0 && c is 0 or 2) || (b == 88 && c == 99)))
                && !(a == 198 && (b is 18 or 19 || (b == 51 && c == 100)))
                && !(a == 203 && b == 0 && c == 113)
                && (a, b, c, d) != (168, 63, 129, 16); // Azure platform virtual address
        }

        // Global unicast only; exclude protocol assignments, transition and documentation ranges.
        return address.ScopeId == 0 && (a & 0xE0) == 0x20
            && !(a == 0x20 && b == 0x01 && (c < 2 || (c == 0x0d && d == 0xb8)))
            && !(a == 0x20 && b == 0x02)
            && !(a == 0x3f && b == 0xff && c < 0x10);
    }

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
