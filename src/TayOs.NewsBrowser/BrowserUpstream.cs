using System.Buffers;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using TayOs.Services;
using TayOs.Services.News;
using NetHeaders = Microsoft.Net.Http.Headers;

namespace TayOs.NewsBrowser;

internal sealed record BrowserHeader(string Name, string Value);

internal sealed record UpstreamResponse(int Status, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body);

internal sealed class BrowserRequestBlockedException(string reason) : Exception(reason);

/// <summary>
/// Sends the sign-in window's requests itself, so every request and redirect hop goes through the hardened handler:
/// public addresses only (resolved, checked and dialed once), no proxy, no automatic redirects, bounded size and time.
/// The browser follows redirects as new requests, which the policy checks again.
/// </summary>
internal sealed class BrowserUpstream(HttpMessageInvoker invoker, TimeProvider time, int maxConcurrentRequests = BrowserUpstream.DefaultMaxConcurrentRequests)
    : IDisposable
{
    internal const int DefaultMaxConcurrentRequests = 8;

    private readonly SemaphoreSlim _admission = new(maxConcurrentRequests, maxConcurrentRequests);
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

    public void Dispose()
    {
        invoker.Dispose();
        _admission.Dispose();
    }

    internal const int MaxRedirects = 10;

    /// <summary>
    /// Sends one routed browser request and hands the response to <paramref name="fulfill"/>, holding a worker-wide
    /// admission slot from before the request is sent until the browser has the response. Buffered responses are therefore
    /// bounded across every window, not just per request.
    /// </summary>
    /// <param name="allow">Checks each subresource redirect hop and returns the normalized target, or null to block it.</param>
    internal async Task ForwardAsync(Uri target, string method, IReadOnlyList<BrowserHeader> headers, byte[]? body,
        bool navigation, Func<Uri, string, Uri?> allow, Func<UpstreamResponse, Task> fulfill, CancellationToken ct)
    {
        using (var wait = new CancellationTokenSource(Timeout, time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, wait.Token))
        {
            try
            {
                await _admission.WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new BrowserRequestBlockedException("Too many sign-in requests are in progress.");
            }
        }
        try
        {
            UpstreamResponse response;
            if (navigation)
            {
                response = await SendAsync(target, method, headers, body, ct);
                if (IsRedirect(response, target, out var location))
                {
                    response = AsNavigationRedirect(response, location!, method, ContentType(headers), body);
                }
            }
            else
            {
                response = await SendFollowingAsync(target, method, headers, body, allow, ct);
            }
            await fulfill(response);
        }
        finally
        {
            _admission.Release();
        }
    }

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
    /// makes the browser request the new address itself, as a new routed navigation that the policy checks. A 307 or 308
    /// after a form submission keeps its method and body: the page submits the same fields to the new address. Other
    /// redirects become a refresh, which is a GET as the redirect requires. Set-Cookie is kept, because it belongs to the
    /// address that answered.
    /// </summary>
    internal static UpstreamResponse AsNavigationRedirect(UpstreamResponse response, Uri location, string method = "GET",
        string? contentType = null, byte[]? body = null)
    {
        if (location.Scheme != Uri.UriSchemeHttps)
        {
            throw new BrowserRequestBlockedException("The redirect is not HTTPS.");
        }
        var headers = response.Headers.Where(pair => pair.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)).ToList();
        headers.Add(new("Content-Type", "text/html; charset=utf-8"));
        headers.Add(new("Cache-Control", "no-store"));
        var address = WebUtility.HtmlEncode(location.AbsoluteUri);
        string page;
        if (response.Status is 307 or 308 && method is not ("GET" or "HEAD"))
        {
            var (enctype, fields) = FormFields(method, contentType, body);
            var inputs = string.Concat(fields.Select(field =>
                $"<input type=\"hidden\" name=\"{WebUtility.HtmlEncode(field.Key)}\" value=\"{WebUtility.HtmlEncode(field.Value)}\">"));
            // Call the prototype's submit, because a field named "submit" would hide the form's own method.
            page = $"<!doctype html><meta charset=\"utf-8\"><form method=\"post\" action=\"{address}\" enctype=\"{enctype}\" " +
                $"accept-charset=\"utf-8\">{inputs}<noscript><button>Continue</button></noscript></form>" +
                "<script>HTMLFormElement.prototype.submit.call(document.forms[0])</script>";
        }
        else
        {
            page = $"<!doctype html><meta http-equiv=\"refresh\" content=\"0;url={address}\">";
        }
        return new UpstreamResponse(200, headers, Encoding.UTF8.GetBytes(page));
    }

    /// <summary>Reads a submitted form's fields in order so the browser can submit them again.</summary>
    private static (string Enctype, List<KeyValuePair<string, string>> Fields) FormFields(string method, string? contentType,
        byte[]? body)
    {
        if (method != "POST")
        {
            throw new BrowserRequestBlockedException("The redirect can't keep this request's method.");
        }
        var fields = new List<KeyValuePair<string, string>>();
        if (body is not { Length: > 0 })
        {
            return ("application/x-www-form-urlencoded", fields);
        }
        if (!NetHeaders.MediaTypeHeaderValue.TryParse(contentType, out var type))
        {
            throw new BrowserRequestBlockedException("The redirect can't keep this request's body.");
        }
        switch (type.MediaType.Value?.ToLowerInvariant())
        {
            case "application/x-www-form-urlencoded":
                var reader = new FormReader(Encoding.UTF8.GetString(body));
                while (reader.ReadNextPair() is { } pair)
                {
                    fields.Add(pair);
                }
                return ("application/x-www-form-urlencoded", fields);
            case "multipart/form-data":
                var boundary = NetHeaders.HeaderUtilities.RemoveQuotes(type.Boundary).Value;
                if (string.IsNullOrEmpty(boundary))
                {
                    break;
                }
                var multipart = new MultipartReader(boundary, new MemoryStream(body));
                // The body is already in memory, so these reads complete synchronously.
                while (multipart.ReadNextSectionAsync().GetAwaiter().GetResult() is { } section)
                {
                    if (section.GetContentDispositionHeader() is not { } disposition
                        || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)
                        || disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                    {
                        throw new BrowserRequestBlockedException("The redirect can't keep this request's body.");
                    }
                    using var value = new StreamReader(section.Body, Encoding.UTF8);
                    fields.Add(new(NetHeaders.HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? "", value.ReadToEnd()));
                }
                return ("multipart/form-data", fields);
        }
        throw new BrowserRequestBlockedException("The redirect can't keep this request's body.");
    }

    private static string? ContentType(IEnumerable<BrowserHeader> headers) =>
        headers.FirstOrDefault(header => header.Name.Equals("content-type", StringComparison.OrdinalIgnoreCase))?.Value;

    /// <summary>
    /// Follows a subresource's redirects here, checking every hop with <paramref name="allow"/>. Cookies and credentials
    /// are only sent to hops on the original origin. Set-Cookie from those hops updates the cookies sent to the next one,
    /// by domain, path and expiry, and is passed to the browser, which applies the final response's cookies to the original
    /// address. Set-Cookie from other origins is dropped.
    /// </summary>
    internal async Task<UpstreamResponse> SendFollowingAsync(Uri target, string method, IReadOnlyList<BrowserHeader> headers,
        byte[]? body, Func<Uri, string, Uri?> allow, CancellationToken ct)
    {
        var origin = target.GetLeftPart(UriPartial.Authority);
        var jar = new CookieJar(headers, time.GetUtcNow());
        var others = headers.Where(IsNotCredential).ToList();
        var authorization = headers.Where(header => header.Name.Equals("authorization", StringComparison.OrdinalIgnoreCase)).ToList();
        var cookies = new List<string>();
        var current = target;
        for (var hop = 0; ; hop++)
        {
            var sameOrigin = current.GetLeftPart(UriPartial.Authority) == origin;
            var send = others;
            if (sameOrigin)
            {
                send = [.. others, .. authorization];
                if (jar.HeaderFor(current) is { } cookie)
                {
                    send.Add(new("Cookie", cookie));
                }
            }
            var response = await SendAsync(current, method, send, body, ct);
            if (sameOrigin)
            {
                foreach (var line in response.Headers.Where(pair => pair.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(pair => pair.Value.Split('\n')))
                {
                    cookies.Add(line);
                    jar.Apply(line, current);
                }
            }
            if (!IsRedirect(response, current, out var location))
            {
                var final = response.Headers.Where(pair => !pair.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)).ToList();
                if (cookies.Count > 0)
                {
                    final.Add(new("Set-Cookie", string.Join("\n", cookies)));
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
                others = others.Where(header => !header.Name.StartsWith("content-", StringComparison.OrdinalIgnoreCase)).ToList();
            }
            current = allow(location!, method) ?? throw new BrowserRequestBlockedException("The redirect is not allowed.");
        }
    }

    private static bool IsNotCredential(BrowserHeader header) =>
        !header.Name.Equals("cookie", StringComparison.OrdinalIgnoreCase)
        && !header.Name.Equals("authorization", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The cookies for one redirect chain on the original origin. It starts with the browser's Cookie header, which the
    /// browser already scoped to the original address, and applies each hop's Set-Cookie like a browser would.
    /// </summary>
    private sealed class CookieJar
    {
        private readonly List<NewsPublisherCookie> _cookies = [];
        private readonly DateTimeOffset _now;

        internal CookieJar(IEnumerable<BrowserHeader> headers, DateTimeOffset now)
        {
            _now = now;
            foreach (var pair in headers.Where(header => header.Name.Equals("cookie", StringComparison.OrdinalIgnoreCase))
                .SelectMany(header => header.Value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
            {
                var split = pair.IndexOf('=');
                _cookies.Add(split < 0 ? new("", pair, "", "/", null, true, false)
                    : new(pair[..split], pair[(split + 1)..], "", "/", null, true, false));
            }
        }

        internal void Apply(string setCookie, Uri hop)
        {
            if (!NetHeaders.SetCookieHeaderValue.TryParse(setCookie, out var parsed))
            {
                return;
            }
            var host = hop.IdnHost;
            var domain = parsed.Domain.HasValue ? "." + parsed.Domain.Value!.TrimStart('.') : host;
            var path = parsed.Path.HasValue && parsed.Path.Value!.StartsWith('/') ? parsed.Path.Value : DefaultPath(hop);
            DateTimeOffset? expires = parsed.MaxAge is { } maxAge ? _now + maxAge : parsed.Expires;
            var cookie = new NewsPublisherCookie(parsed.Name.Value ?? "", parsed.Value.Value ?? "", domain, path, expires, true, false);
            if (!cookie.DomainMatches(host))
            {
                return;
            }
            // The browser's own cookies have no known path or domain, so a cookie of the same name replaces them too.
            _cookies.RemoveAll(existing => existing.Name == cookie.Name && (existing.Path == cookie.Path || existing.Domain.Length == 0));
            if (!cookie.IsExpired(_now))
            {
                _cookies.Add(cookie);
            }
        }

        internal string? HeaderFor(Uri hop)
        {
            var cookies = _cookies.Where(cookie => cookie.PathMatches(hop.AbsolutePath))
                .OrderByDescending(cookie => cookie.Path.Length)
                .Select(cookie => cookie.Name.Length == 0 ? cookie.Value : $"{cookie.Name}={cookie.Value}").ToArray();
            return cookies.Length == 0 ? null : string.Join("; ", cookies);
        }

        private static string DefaultPath(Uri uri)
        {
            var path = uri.AbsolutePath;
            var last = path.LastIndexOf('/');
            return last <= 0 ? "/" : path[..last];
        }
    }
}