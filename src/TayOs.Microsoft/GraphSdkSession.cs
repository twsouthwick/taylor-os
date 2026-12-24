using System.Net;
using System.Text.Json;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Abstractions.Serialization;
using Microsoft.Kiota.Http.HttpClientLibrary;
using Microsoft.Kiota.Serialization.Json;

namespace TayOs.Providers.Microsoft;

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

    public static bool IsGraphPagingEndpoint(Uri uri)
    {
        if (!IsGraphEndpoint(uri) || uri.Fragment.Length != 0)
        {
            return false;
        }

        // Uri.AbsolutePath has already collapsed dot segments. Check the original path before comparing resources.
        var original = uri.OriginalString.Trim();
        if (!original.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var end = original.IndexOfAny(['?', '#']);
        var authorityAndPath = original["https://".Length..(end < 0 ? original.Length : end)];
        return !authorityAndPath.Contains('\\')
            && !authorityAndPath.Split('/').Any(segment => Uri.UnescapeDataString(segment) is "." or "..");
    }

    public static string CalendarPagingPath(string path) => CollectionPagingPath(path, "calendars", "calendarView");

    // Split before decoding so an escaped slash stays inside the ID. Normalize only for comparison; send Graph's URL unchanged.
    public static string CollectionPagingPath(string path, string keyedCollection, string childCollection)
    {
        var segments = path.Split('/').Select(Uri.UnescapeDataString).ToList();
        var keyPrefix = keyedCollection + "('";
        const string keySuffix = "')";
        if (segments.Count >= 3 && segments[^1] == childCollection)
        {
            var segment = segments[^2];
            if (segment.Length > keyPrefix.Length + keySuffix.Length
                && segment.StartsWith(keyPrefix, StringComparison.Ordinal)
                && segment.EndsWith(keySuffix, StringComparison.Ordinal))
            {
                var key = segment[keyPrefix.Length..^keySuffix.Length];
                if (!key.Replace("''", "", StringComparison.Ordinal).Contains('\''))
                {
                    var index = segments.Count - 2;
                    segments[index] = keyedCollection;
                    segments.Insert(index + 1, key.Replace("''", "'", StringComparison.Ordinal));
                }
            }
        }
        return string.Join('/', segments.Select(Uri.EscapeDataString));
    }

    /// <summary>
    /// Explains why a continuation link was rejected, including the full link and request URLs (IDs and query values
    /// included) so the actual Graph shape can be compared. Only URL credentials are removed.
    /// </summary>
    public static string DescribeContinuation(string link, Uri request, bool repeated)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri))
        {
            return $"the link is not an absolute URL: {Uri.EscapeDataString(link)}";
        }
        var reason = !IsGraphEndpoint(uri) ? $"the link is not HTTPS on {Host}"
            : uri.Fragment.Length != 0 ? "the link has a fragment"
            : repeated ? "the link repeats a page already read"
            : "the link doesn't match the request path";
        return $"{reason}. Link: {WithoutCredentials(uri)} Request: {WithoutCredentials(request)}";
    }

    private static string WithoutCredentials(Uri uri) =>
        uri.UserInfo.Length == 0 ? uri.AbsoluteUri : new UriBuilder(uri) { UserName = "", Password = "" }.Uri.AbsoluteUri;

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
