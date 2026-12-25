using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Google.Apis.Calendar.v3;
using Google.Apis.Gmail.v1;
using Google.Apis.Http;
using Google.Apis.Requests;
using Google.Apis.Services;
using Google.Apis.Tasks.v1;

namespace TayOs.Provider.Google;

/// <summary>A Google API response Taylor OS could not read as the SDK's typed model.</summary>
internal sealed class GooglePayloadException() : JsonException("Google returned unreadable data.");

/// <summary>
/// The official Gmail v1, Calendar v3 and Tasks v1 .NET clients. Their request builders form every Gmail, Google Calendar
/// and Google Tasks request and their models decode every response, but each request is sent once through the caller's
/// <see cref="HttpClient"/> with one delegated grant. The SDK's own transport, with its retries, back-off, redirects and
/// credential refresh, is never used, so it can't replay a write or send the grant anywhere else.
/// </summary>
internal static class GoogleSdkSession
{
    public static GmailService Gmail { get; } = new(Initializer());

    public static CalendarService Calendar { get; } = new(Initializer());

    public static TasksService Tasks { get; } = new(Initializer());

    /// <summary>
    /// Sends one SDK-built request once and returns the raw response for the adapter's own status and body handling.
    /// The caller disposes the response. Unless <paramref name="completion"/> asks for headers only, the response is buffered
    /// within the client's timeout and size limit. <paramref name="prepare"/> can replace the body or add headers, such as a
    /// precondition, before the endpoint is checked.
    /// </summary>
    public static async Task<HttpResponseMessage> SendRawAsync(HttpClient client, IClientServiceRequest request, string accessToken,
        CancellationToken ct, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
        Action<HttpRequestMessage>? prepare = null)
    {
        using var message = request.CreateRequest(overrideGZipEnabled: false);
        prepare?.Invoke(message);
        if (message.RequestUri is not { } uri || !IsGoogleApiEndpoint(uri))
        {
            throw new InvalidOperationException("The Google SDK built a request for an unexpected endpoint.");
        }
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await client.SendAsync(message, completion, ct);
    }

    /// <summary>
    /// Sends one SDK-built GET and maps it like every Inbox reader: an unavailable provider or a redirect is transient, and
    /// a successful response must be a JSON object the SDK model can read. Unsuccessful statuses return no body, only the
    /// provider's error text for the adapter's own mapping. <paramref name="validate"/> checks a successful JSON root before
    /// decoding, for malformed fields the SDK model would read as missing, such as a null list.
    /// </summary>
    public static async Task<(HttpStatusCode Status, T? Body, string Error)> GetAsync<T>(HttpClient client,
        IClientServiceRequest<T> request, string accessToken, CancellationToken ct, Action<JsonElement>? validate = null)
        where T : class
    {
        HttpStatusCode status;
        JsonDocument? json;
        using (var response = await SendRawAsync(client, request, accessToken, ct))
        {
            (status, json) = await InboxReaderHttp.ReadAsync(response, ct);
        }
        using (json)
        {
            if (status is >= HttpStatusCode.OK and <= (HttpStatusCode)299 && json is not null)
            {
                validate?.Invoke(json.RootElement);
            }
            return status is >= HttpStatusCode.OK and <= (HttpStatusCode)299 && json is not null
                ? (status, Decode<T>(request.Service, json.RootElement.GetRawText()), "")
                : (status, null, InboxReaderHttp.ErrorText(json));
        }
    }

    /// <summary>Reads a successful body as the SDK model, or throws <see cref="GooglePayloadException"/>.</summary>
    public static T Decode<T>(IClientService service, string body) where T : class
    {
        try
        {
            return service.Serializer.Deserialize<T>(body) ?? throw new GooglePayloadException();
        }
        catch (Newtonsoft.Json.JsonException)
        {
            throw new GooglePayloadException();
        }
    }

    /// <summary>Whether <paramref name="uri"/> is a Gmail, Google Calendar or Google Tasks endpoint the delegated grant may be sent to.</summary>
    public static bool IsGoogleApiEndpoint(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps
        && uri.IdnHost is "gmail.googleapis.com" or "www.googleapis.com" or "tasks.googleapis.com" && uri.IsDefaultPort && uri.UserInfo.Length == 0;

    private static BaseClientService.Initializer Initializer() => new()
    {
        ApplicationName = "Taylor OS",
        GZipEnabled = false,
        DefaultExponentialBackOffPolicy = ExponentialBackOffPolicy.None,
        HttpClientFactory = new NoTransportFactory()
    };

    // The services need an HttpClient, but every request goes through SendRawAsync. Executing an SDK request directly
    // would bypass the caller's client and its no-replay mapping, so the SDK's own transport refuses to send.
    private sealed class NoTransportFactory : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new NoTransportHandler();
    }

    private sealed class NoTransportHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Google API requests must be sent with GoogleSdkSession.SendRawAsync.");
    }
}
