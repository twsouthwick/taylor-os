using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace TayOs.Services.News;

/// <summary>The browser worker's address and shared key. The AppHost supplies both; without them sign-in is unavailable.</summary>
internal sealed class NewsBrowserOptions
{
    public Uri? Url { get; set; }
    public string? Key { get; set; }
}

internal interface INewsBrowserWorker
{
    bool IsAvailable { get; }
    Task<string> StartAsync(NewsBrowserSignInRequest request, CancellationToken ct);
    /// <summary>Returns the publisher's cookies and closes the window, or null if the attempt no longer exists.</summary>
    Task<NewsPublisherCookie[]?> FinishAsync(string attemptId, CancellationToken ct);
    Task CancelAsync(string attemptId, CancellationToken ct);
}

/// <summary>Calls the separate browser worker process. The worker never sees owner identities or stores session state.</summary>
internal sealed class NewsBrowserClient(HttpClient client, IOptions<NewsBrowserOptions> options) : INewsBrowserWorker
{
    internal const string HttpClientName = "news-browser";
    internal const string KeyHeader = "X-TaylorOS-Browser-Key";
    internal const string Unavailable = "Publisher sign-in is unavailable: the browser worker could not be reached.";

    public bool IsAvailable => options.Value is { Url: not null, Key.Length: > 0 };

    public async Task<string> StartAsync(NewsBrowserSignInRequest request, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "sign-in", JsonContent.Create(request), ct);
        Check(response);
        return (await response.Content.ReadFromJsonAsync<NewsBrowserSignInStarted>(ct))?.AttemptId
            ?? throw new FeedInputException(Unavailable);
    }

    public async Task<NewsPublisherCookie[]?> FinishAsync(string attemptId, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, $"sign-in/{Uri.EscapeDataString(attemptId)}/finish", null, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        Check(response);
        return (await response.Content.ReadFromJsonAsync<NewsBrowserSignInResult>(ct))?.Cookies ?? [];
    }

    public async Task CancelAsync(string attemptId, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"sign-in/{Uri.EscapeDataString(attemptId)}", null, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        if (!IsAvailable)
        {
            throw new FeedInputException(Unavailable);
        }
        using var request = new HttpRequestMessage(method, new Uri(options.Value.Url!, path)) { Content = content };
        request.Headers.Add(KeyHeader, options.Value.Key);
        try
        {
            return await client.SendAsync(request, ct);
        }
        catch (HttpRequestException)
        {
            throw new FeedInputException(Unavailable, transient: true);
        }
    }

    private static void Check(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new FeedInputException(Unavailable, transient: (int)response.StatusCode >= 500);
        }
    }

    internal static void AddNewsBrowser(IServiceCollection services)
    {
        services.AddOptions<NewsBrowserOptions>();
        services.AddHttpClient<INewsBrowserWorker, NewsBrowserClient>(HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.MaxResponseContentBufferSize = 1024 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .AddServiceDiscovery();
    }
}
