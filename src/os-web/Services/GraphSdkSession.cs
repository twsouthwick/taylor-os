using System.Net;
using System.Text.Json;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Abstractions.Serialization;
using Microsoft.Kiota.Http.HttpClientLibrary;
using Microsoft.Kiota.Serialization.Json;

namespace TayOs.Services;

/// <summary>A Graph response Taylor OS could not read. The path is adapter-owned, never taken from the response.</summary>
internal sealed class GraphPayloadException(string jsonPath) : Exception("Microsoft Graph returned unreadable data.")
{
    public string JsonPath { get; } = jsonPath;
}

/// <summary>
/// One delegated grant's Microsoft Graph SDK v1.0 client over the caller's <see cref="HttpClient"/>. The client adds
/// no Graph middleware, so there is no SDK retry or redirect handling on top of the caller's own policy. The grant is
/// sent only to <c>https://graph.microsoft.com</c>. Requests must be sequential: <see cref="SendAsync"/> pairs each
/// typed result with the raw JSON root it was read from, so adapters can validate fields the SDK would silently drop.
/// </summary>
internal sealed class GraphSdkSession
{
    public const string Host = "graph.microsoft.com";
    public const string BaseUrl = "https://graph.microsoft.com/v1.0";

    private readonly CapturingJsonParseNodeFactory parser = new();

    public GraphSdkSession(HttpClient http, string accessToken)
    {
        var auth = new BaseBearerTokenAuthenticationProvider(new GrantAccessTokenProvider(accessToken));
        Client = new GraphServiceClient(new HttpClientRequestAdapter(auth, parser, httpClient: http), BaseUrl);
    }

    public GraphServiceClient Client { get; }

    /// <summary>
    /// Sends one request built with the SDK's request builders (or, for a validated continuation link, its URI) and
    /// returns the raw response for the adapter's own status and body handling. The caller disposes the response.
    /// A continuous-access claims challenge is returned as its 401 instead of being re-sent with the same grant.
    /// </summary>
    public async Task<HttpResponseMessage> SendRawAsync(RequestInformation request, CancellationToken ct)
    {
        var handler = new NativeResponseHandler();
        request.AddRequestOptions([new ResponseHandlerOption { ResponseHandler = handler }]);
        try
        {
            await Client.RequestAdapter.SendNoContentAsync(request, cancellationToken: ct);
        }
        catch (ClaimsChallengeException)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }
        return handler.Value as HttpResponseMessage
            ?? throw new HttpRequestException("Microsoft Graph did not return a response.");
    }

    /// <summary>A GET for a continuation link the caller has already validated with <see cref="IsGraphEndpoint"/>.</summary>
    public static RequestInformation Get(Uri uri)
    {
        var request = new RequestInformation { HttpMethod = Method.GET, URI = uri };
        request.Headers.TryAdd("Accept", "application/json");
        return request;
    }

    /// <summary>Whether <paramref name="uri"/> is a Graph endpoint the delegated grant may be sent to.</summary>
    public static bool IsGraphEndpoint(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps
        && uri.IdnHost == Host && uri.IsDefaultPort && uri.UserInfo.Length == 0;

    // Outlook can escape an ID differently from Kiota (for example literal '=' versus %3D). Compare paths one segment
    // at a time in a canonical escaping, so an escaped '/' can't change the segment structure. Comparison only; the
    // URL sent to Graph is never rewritten.
    public static string CalendarPagingPath(string path) =>
        string.Join('/', path.Split('/').Select(segment => Uri.EscapeDataString(Uri.UnescapeDataString(segment))));

    private static readonly HashSet<string> KnownSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "v1.0", "beta", "me", "users", "calendar", "calendars", "calendarGroups", "calendarView", "events",
        "instances", "exceptionOccurrences", "delta",
    };

    /// <summary>
    /// Explains why a continuation link was rejected using only its structure: Graph path keywords, query parameter
    /// names and escape sequences. IDs, query values, other hosts and credentials are replaced or omitted.
    /// </summary>
    public static string DescribeContinuation(string link, Uri request, bool repeated)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri))
        {
            return "the link is not an absolute URL";
        }
        if (!IsGraphEndpoint(uri))
        {
            var problems = new List<string>();
            if (uri.Scheme != Uri.UriSchemeHttps) problems.Add($"scheme {(uri.Scheme is "http" ? "http" : "other")}");
            if (uri.IdnHost != Host) problems.Add("another host");
            if (!uri.IsDefaultPort) problems.Add("a non-default port");
            if (uri.UserInfo.Length != 0) problems.Add("credentials");
            return $"the link is not HTTPS on {Host} ({string.Join(", ", problems)})";
        }
        if (uri.Fragment.Length != 0)
        {
            return "the link has a fragment";
        }
        if (repeated)
        {
            return $"the link repeats a page already read ({Shape(uri)})";
        }
        return $"the link {Shape(uri)} doesn't match the request {Shape(request)}";
    }

    private static string Shape(Uri uri)
    {
        var path = string.Join('/', uri.AbsolutePath.Split('/').Select(segment =>
        {
            if (KnownSegments.Contains(segment))
            {
                return segment;
            }
            var key = segment.IndexOf('(');
            return key > 0 && segment.EndsWith(')') && KnownSegments.Contains(segment[..key]) ? segment[..key] + "({id})" : "{id}";
        }));
        var names = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair =>
        {
            var name = Uri.UnescapeDataString(pair.Split('=')[0]);
            return System.Text.RegularExpressions.Regex.IsMatch(name, @"^\$?[A-Za-z][A-Za-z0-9]{0,31}$") ? name : "{param}";
        });
        var escapes = System.Text.RegularExpressions.Regex.Matches(uri.AbsolutePath, "%[0-9A-Fa-f]{2}")
            .Select(m => m.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return $"{path}?{string.Join('&', names)} [path escapes: {(escapes.Length == 0 ? "none" : string.Join(' ', escapes))}]";
    }

    /// <summary>
    /// Sends one SDK request. Unsuccessful statuses map to <see cref="AccountProviderException"/> (reconnect or throttling)
    /// or <see cref="HttpRequestException"/> with only the status code; unreadable bodies throw
    /// <see cref="GraphPayloadException"/>. Neither carries response content.
    /// </summary>
    public async Task<(T Result, JsonElement Root)> SendAsync<T>(Func<GraphServiceClient, Task<T?>> request)
        where T : class
    {
        parser.Reset();
        T? result;
        try
        {
            result = await request(Client);
        }
        catch (ClaimsChallengeException)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        catch (ApiException ex)
        {
            throw ex.ResponseStatusCode switch
            {
                (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden =>
                    new AccountProviderException(AccountProviderFailure.ReconnectRequired),
                (int)HttpStatusCode.TooManyRequests => new AccountProviderException(AccountProviderFailure.Throttled),
                > 0 and var status => new HttpRequestException("Microsoft Graph returned an unsuccessful status.", null,
                    (HttpStatusCode)status),
                _ => new HttpRequestException("Microsoft Graph returned an unsuccessful response.")
            };
        }
        catch (Exception ex) when (parser.Root is not null && ex is InvalidOperationException or FormatException or JsonException)
        {
            throw new GraphPayloadException("$");
        }
        return result is not null && parser.Root is { ValueKind: JsonValueKind.Object } root
            ? (result, root) : throw new GraphPayloadException("$");
    }

    private sealed class GrantAccessTokenProvider(string accessToken) : IAccessTokenProvider
    {
        public AllowedHostsValidator AllowedHostsValidator { get; } = new([Host]);

        public Task<string> GetAuthorizationTokenAsync(Uri uri, Dictionary<string, object>? additionalAuthenticationContext = null,
            CancellationToken cancellationToken = default)
        {
            // The SDK resends a request once with the challenge's claims. A stored grant can't satisfy them, and a
            // resend could repeat a write, so the challenge ends the request instead.
            if (additionalAuthenticationContext?.ContainsKey("claims") == true)
            {
                throw new ClaimsChallengeException();
            }
            return Task.FromResult(IsGraphEndpoint(uri) && AllowedHostsValidator.IsUrlHostValid(uri) ? accessToken : string.Empty);
        }
    }

    private sealed class ClaimsChallengeException() : Exception("Microsoft Graph issued a claims challenge.");

    // Reads every response body (success or error) once. Unreadable JSON or a non-JSON body parses as an empty object so
    // error statuses still map by status code; a successful request then fails on the missing root.
    private sealed class CapturingJsonParseNodeFactory : IParseNodeFactory
    {
        private static readonly JsonElement Empty = JsonDocument.Parse("{}").RootElement.Clone();

        public string ValidContentType => "application/json";

        public JsonElement? Root { get; private set; }

        public void Reset() => Root = null;

        public async Task<IParseNode> GetRootParseNodeAsync(string contentType, Stream content, CancellationToken cancellationToken)
        {
            Root = null;
            if (!string.Equals(contentType, ValidContentType, StringComparison.OrdinalIgnoreCase))
            {
                return new JsonParseNode(Empty);
            }
            try
            {
                using var document = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);
                Root = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return new JsonParseNode(Empty);
            }
            return new JsonParseNode(Root.Value);
        }
    }
}
