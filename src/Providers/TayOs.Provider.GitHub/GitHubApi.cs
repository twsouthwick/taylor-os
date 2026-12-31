using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TayOs.Provider.GitHub;

/// <summary>
/// Reads the GitHub REST API for one account. Only relative paths on <c>api.github.com</c> are sent, so the token never
/// leaves GitHub. An OAuth account sends its delegated token; a personal access token account sends through the host's
/// authenticated, origin-bound client, which adds the saved key. A rejected token asks the owner to reconnect or update
/// the key, and rate limits are reported as throttling.
/// </summary>
internal sealed class GitHubApi
{
    internal static readonly Uri BaseAddress = new("https://api.github.com/");
    internal const string MediaType = "application/vnd.github+json";
    internal const string VersionHeader = "X-GitHub-Api-Version";
    internal const string Version = "2022-11-28";
    internal const string UserAgent = "TayOs (+https://github.com/twsouthwick/taylor-os)";
    private const long MaxResponseBytes = 4 * 1024 * 1024;
    private const long MaxErrorBytes = 64 * 1024;

    private readonly HttpClient _client;
    private readonly IAccountFeatureContext? _delegated;

    private GitHubApi(HttpClient client, IAccountFeatureContext? delegated)
    {
        _client = client;
        _delegated = delegated;
    }

    /// <summary>An OAuth account: each request carries the context's delegated token.</summary>
    internal static GitHubApi ForDelegated(IAccountFeatureContext context, HttpClient client) => new(client, context);

    /// <summary>A personal access token account: the host's client adds the saved key to each request.</summary>
    internal static GitHubApi ForCredential(HttpClient client) => new(client, null);

    /// <summary>GETs <paramref name="path"/>, relative to the API root, and returns its JSON body.</summary>
    public async Task<JsonDocument> GetAsync(string path, CancellationToken ct) =>
        await GetWithinLimitAsync(path, ct) ?? throw new AccountProviderException(AccountProviderFailure.Transient);

    /// <summary>Returns null only when the successful response exceeds the byte limit.</summary>
    internal Task<JsonDocument?> GetWithinLimitAsync(string path, CancellationToken ct)
    {
        if (!Uri.TryCreate(path, UriKind.Relative, out var relative) || path.StartsWith('/') || path.StartsWith('\\'))
        {
            throw new ArgumentException("Use a path relative to the GitHub API root.", nameof(path));
        }
        if (_delegated is { IsCurrentClient: false })
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }

        var uri = new Uri(BaseAddress, relative);
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != BaseAddress.Host)
        {
            throw new ArgumentException("Use a path relative to the GitHub API root.", nameof(path));
        }
        return _delegated is { } context
            ? context.Tokens.ReadWithRetryAsync(token => SendAsync(uri, token, ct), ct)
            : SendAsync(uri, null, ct);
    }

    /// <summary>Creates a GET with GitHub's media type, API version and user agent, and an optional bearer token.</summary>
    internal static HttpRequestMessage CreateRequest(Uri uri, string? accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaType));
        request.Headers.Add(VersionHeader, Version);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        return request;
    }

    private async Task<JsonDocument?> SendAsync(Uri uri, string? accessToken, CancellationToken ct)
    {
        using var request = CreateRequest(uri, accessToken);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await ThrowIfFailedAsync(response, ct);
        return await ReadJsonAsync(response, ct);
    }

    /// <summary>Reads a bounded JSON body; null when it exceeds the limit. A malformed body is a transient failure.</summary>
    internal static async Task<JsonDocument?> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await BoundedContent.ReadAsync(response.Content, MaxResponseBytes, ct);
        if (body is null)
            return null;
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
    }

    /// <summary>Maps an unsuccessful GitHub response to the provider failure the job reports.</summary>
    internal static async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            case HttpStatusCode.TooManyRequests:
                throw new AccountProviderException(AccountProviderFailure.Throttled);
            case HttpStatusCode.Forbidden when await IsRateLimitedAsync(response, ct):
                throw new AccountProviderException(AccountProviderFailure.Throttled);
            // A missing grant, an organization's OAuth app restrictions or a removed resource hide just this resource.
            case HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone:
                throw new AccountProviderException(AccountProviderFailure.NotFound);
            default:
                throw new AccountProviderException(AccountProviderFailure.Transient);
        }
    }

    // Primary limits set x-ratelimit-remaining to 0; secondary limits may send retry-after or only say so in the message.
    private static async Task<bool> IsRateLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Headers.RetryAfter is not null
            || response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault()?.Trim() == "0")
        {
            return true;
        }

        try
        {
            var body = await BoundedContent.ReadAsync(response.Content, MaxErrorBytes, ct);
            return body is not null && Encoding.UTF8.GetString(body).Contains("rate limit", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }
}
