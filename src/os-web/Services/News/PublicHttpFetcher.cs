using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace TayOs.Services.News;

internal sealed class FeedInputException(string message, bool transient = false) : Exception(message)
{
    public bool IsTransient { get; } = transient;
}

internal sealed record FeedValidators(string Url, string? ETag, DateTimeOffset? LastModified);

/// <summary>
/// <paramref name="CanonicalUrl"/> follows only an unbroken chain of permanent (301/308) redirects
/// from the requested URL; <paramref name="FinalUrl"/> is where the body was actually served.
/// </summary>
internal sealed record FeedResponse(Uri CanonicalUrl, Uri FinalUrl, byte[] Body, string? Charset,
    FeedValidators Validators, bool NotModified = false);

internal sealed class PublicHttpFetcher(HttpClient client) : IDisposable
{
    internal const int MaxBytes = 1024 * 1024;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const int MaxRedirects = 3;

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        MaxResponseHeadersLength = 32,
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

    internal async Task<FeedResponse> FetchAsync(Uri uri, CancellationToken ct, FeedValidators? validators = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        try
        {
            uri = ParseUrl(uri.AbsoluteUri);
            var canonical = uri;
            var permanent = true;
            for (var redirects = 0; ; redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                // Validators describe only the URL that served the representation, not a redirect hop.
                if (validators is not null && string.Equals(uri.AbsoluteUri, validators.Url, StringComparison.Ordinal))
                {
                    if (EntityTagHeaderValue.TryParse(validators.ETag, out var tag) && tag != EntityTagHeaderValue.Any)
                    {
                        request.Headers.IfNoneMatch.Add(tag);
                    }
                    request.Headers.IfModifiedSince = validators.LastModified;
                }

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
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

                    uri = ParseUrl(target.AbsoluteUri);
                    permanent &= status is 301 or 308;
                    if (permanent)
                    {
                        canonical = uri;
                    }
                    continue;
                }

                var responseValidators = new FeedValidators(uri.AbsoluteUri,
                    response.Headers.ETag?.ToString(), response.Content.Headers.LastModified);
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
                    throw new FeedInputException($"The feed server returned HTTP {status}.", transient: status is 408 or 429 or >= 500);
                }

                if (response.Content.Headers.ContentLength > MaxBytes)
                {
                    throw new FeedInputException("The feed response exceeds 1 MiB.");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                byte[] body;
                try
                {
                    body = await ReadBoundedAsync(stream, "The feed response exceeds 1 MiB.", deadline.Token);
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
                {
                    // Content decoding runs during the read: gzip/deflate throw InvalidDataException,
                    // Brotli throws InvalidOperationException.
                    throw new FeedInputException("The feed response could not be decompressed.");
                }

                return new FeedResponse(canonical, uri, body, response.Content.Headers.ContentType?.CharSet, responseValidators);
            }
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
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, string tooLarge, CancellationToken ct)
    {
        using var result = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int count;
            while ((count = await stream.ReadAsync(buffer.AsMemory(0,
                Math.Min(buffer.Length, MaxBytes + 1 - (int)result.Length)), ct)) != 0)
            {
                if (result.Length + count > MaxBytes)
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

    public void Dispose() => client.Dispose();
}
