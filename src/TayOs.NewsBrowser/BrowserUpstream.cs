using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using TayOs.Services;

namespace TayOs.NewsBrowser;

internal sealed record BrowserHeader(string Name, string Value);

internal sealed record UpstreamResponse(int Status, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body);

internal sealed class BrowserRequestBlockedException(string reason) : Exception(reason);

/// <summary>
/// Sends the sign-in window's requests itself, so every request and redirect hop goes through the hardened handler:
/// public addresses only (resolved, checked and dialed once), no proxy, no automatic redirects, bounded size and time.
/// The browser follows redirects as new requests, which the policy checks again.
/// </summary>
internal sealed class BrowserUpstream(HttpMessageInvoker invoker, TimeProvider time) : IDisposable
{
    internal const int MaxResponseBytes = 16 * 1024 * 1024;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> RequestHeadersToDrop = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "connection", "keep-alive", "proxy-authorization", "proxy-connection", "te", "trailer", "transfer-encoding",
        "upgrade", "content-length", "accept-encoding"
    };

    private static readonly HashSet<string> ResponseHeadersToDrop = new(StringComparer.OrdinalIgnoreCase)
    {
        "connection", "keep-alive", "proxy-authenticate", "trailer", "transfer-encoding", "upgrade", "content-length",
        "content-encoding", "alt-svc"
    };

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        AutomaticDecompression = DecompressionMethods.All,
        MaxResponseHeadersLength = 64,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = (context, ct) => PublicDestinationPolicy.ConnectAsync(context.DnsEndPoint, ct)
    };

    internal async Task<UpstreamResponse> SendAsync(Uri target, string method, IEnumerable<BrowserHeader> headers, byte[]? body,
        CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var request = new HttpRequestMessage(new HttpMethod(method), target);
        if (body is { Length: > 0 })
        {
            request.Content = new ByteArrayContent(body);
        }
        foreach (var header in headers)
        {
            if (header.Name.StartsWith(':') || RequestHeadersToDrop.Contains(header.Name))
            {
                continue;
            }
            if (!request.Headers.TryAddWithoutValidation(header.Name, header.Value))
            {
                request.Content ??= new ByteArrayContent([]);
                request.Content.Headers.TryAddWithoutValidation(header.Name, header.Value);
            }
        }

        try
        {
            using var response = await invoker.SendAsync(request, linked.Token);
            if (response.Content.Headers.ContentDisposition is { DispositionType: var disposition }
                && disposition.Equals("attachment", StringComparison.OrdinalIgnoreCase))
            {
                throw new BrowserRequestBlockedException("Downloads are disabled.");
            }
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
            {
                throw new BrowserRequestBlockedException("The response is too large.");
            }
            var bytes = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(linked.Token), linked.Token);
            return new UpstreamResponse((int)response.StatusCode, Headers(response), bytes);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BrowserRequestBlockedException("The request timed out.");
        }
        catch (HttpRequestException ex) when (ex.InnerException is DestinationBlockedException blocked)
        {
            throw new BrowserRequestBlockedException(blocked.Message);
        }
    }

    private static List<KeyValuePair<string, string>> Headers(HttpResponseMessage response)
    {
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            if (ResponseHeadersToDrop.Contains(name))
            {
                continue;
            }
            // Playwright reads multiple values of one header, such as Set-Cookie, from newline-separated text.
            headers.Add(new(name, string.Join(name.Equals("set-cookie", StringComparison.OrdinalIgnoreCase) ? "\n" : ", ", values)));
        }
        return headers;
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken ct)
    {
        await using var _ = stream;
        using var result = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int count;
            while ((count = await stream.ReadAsync(buffer, ct)) != 0)
            {
                if (result.Length + count > MaxResponseBytes)
                {
                    throw new BrowserRequestBlockedException("The response is too large.");
                }
                result.Write(buffer, 0, count);
            }
            return result.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose() => invoker.Dispose();

    internal const int MaxRedirects = 10;

    internal static bool IsRedirect(UpstreamResponse response, Uri target, out Uri? location)
    {
        location = null;
        if (response.Status is not (301 or 302 or 303 or 307 or 308))
        {
            return false;
        }
        var header = response.Headers.FirstOrDefault(pair => pair.Key.Equals("location", StringComparison.OrdinalIgnoreCase)).Value;
        if (header is null || !Uri.TryCreate(target, header, out var next))
        {
            return false;
        }
        location = next;
        return true;
    }

    /// <summary>
    /// Chromium follows a fulfilled redirect outside request routing, so a navigation redirect is returned as a page that
    /// refreshes to the new address. The browser then requests it as a new, routed navigation that the policy checks.
    /// </summary>
    internal static UpstreamResponse AsNavigationRedirect(UpstreamResponse response, Uri location)
    {
        if (location.Scheme != Uri.UriSchemeHttps)
        {
            throw new BrowserRequestBlockedException("The redirect is not HTTPS.");
        }
        var headers = response.Headers.Where(pair => pair.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)).ToList();
        headers.Add(new("Content-Type", "text/html; charset=utf-8"));
        headers.Add(new("Cache-Control", "no-store"));
        var body = $"<!doctype html><meta http-equiv=\"refresh\" content=\"0;url={System.Net.WebUtility.HtmlEncode(location.AbsoluteUri)}\">";
        return new UpstreamResponse(200, headers, System.Text.Encoding.UTF8.GetBytes(body));
    }

    /// <summary>
    /// Follows a subresource's redirects here, checking every hop with <paramref name="allow"/>. Cookies and credentials
    /// are only sent to, and Set-Cookie only kept from, hops on the original origin, because the browser applies the
    /// final response's cookies to the original address.
    /// </summary>
    internal async Task<UpstreamResponse> SendFollowingAsync(Uri target, string method, IReadOnlyList<BrowserHeader> headers,
        byte[]? body, Func<Uri, string, Uri?> allow, CancellationToken ct)
    {
        var origin = target.GetLeftPart(UriPartial.Authority);
        var cookies = new List<KeyValuePair<string, string>>();
        var current = target;
        for (var hop = 0; ; hop++)
        {
            var sameOrigin = current.GetLeftPart(UriPartial.Authority) == origin;
            var response = await SendAsync(current, method, sameOrigin ? headers : headers.Where(IsNotCredential), body, ct);
            if (sameOrigin)
            {
                cookies.AddRange(response.Headers.Where(pair => pair.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)));
            }
            if (!IsRedirect(response, current, out var location))
            {
                var final = response.Headers.Where(pair => !pair.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)).ToList();
                if (cookies.Count > 0)
                {
                    final.Add(new("Set-Cookie", string.Join("\n", cookies.Select(pair => pair.Value))));
                }
                return response with { Headers = final };
            }
            if (hop >= MaxRedirects)
            {
                throw new BrowserRequestBlockedException("Too many redirects.");
            }
            if (response.Status == 303 || (response.Status is 301 or 302 && method == "POST"))
            {
                method = "GET";
                body = null;
                headers = headers.Where(header => !header.Name.StartsWith("content-", StringComparison.OrdinalIgnoreCase)).ToList();
            }
            current = allow(location!, method) ?? throw new BrowserRequestBlockedException("The redirect is not allowed.");
        }
    }

    private static bool IsNotCredential(BrowserHeader header) =>
        !header.Name.Equals("cookie", StringComparison.OrdinalIgnoreCase)
        && !header.Name.Equals("authorization", StringComparison.OrdinalIgnoreCase);
}
