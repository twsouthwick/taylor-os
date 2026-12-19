using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TayOs.Data;

namespace TayOs.Services;

internal static class OneClickUnsubscribe
{
    private const string ListHeader = "List-Unsubscribe";
    private const string PostHeader = "List-Unsubscribe-Post";
    internal const string Form = "List-Unsubscribe=One-Click";

    // Only the protocol headers opt a message into one-click POST. Links in bodies, mailto and bare list URLs do not.
    public static Uri? ReadEndpoint(JsonElement message, string property)
    {
        if (!message.TryGetProperty(property, out var headers) || headers.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? list = null, post = null;
        foreach (var header in headers.EnumerateArray())
        {
            var name = OAuthEmailProvider.ReadString(header, "name");
            if (string.Equals(name, ListHeader, StringComparison.OrdinalIgnoreCase))
            {
                if (list is not null || OAuthEmailProvider.ReadString(header, "value") is not { } value) return null;
                list = value;
            }
            else if (string.Equals(name, PostHeader, StringComparison.OrdinalIgnoreCase))
            {
                if (post is not null || OAuthEmailProvider.ReadString(header, "value") is not { } value) return null;
                post = value;
            }
        }
        if (post?.Trim() != Form || list is not { Length: > 0 and <= 4096 })
        {
            return null;
        }

        Uri? endpoint = null;
        var remaining = list.AsSpan().Trim();
        while (!remaining.IsEmpty)
        {
            var end = remaining.IndexOf('>');
            if (end < 2 || remaining[0] != '<')
            {
                return null;
            }
            var url = remaining[1..end].ToString();
            if (url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return null;
            }
            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                if (endpoint is not null || !InboxUnsubscribe.TryNormalize(uri, out endpoint)) return null;
            }
            else if (uri.Scheme != Uri.UriSchemeMailto)
            {
                return null;
            }
            remaining = remaining[(end + 1)..].TrimStart();
            if (remaining.IsEmpty) break;
            if (remaining[0] != ',') return null;
            remaining = remaining[1..].TrimStart();
            if (remaining.IsEmpty) return null;
        }
        return endpoint;
    }
}

internal interface IUnsubscribeSender
{
    Task<CleanupUnsubscribeOutcome> SendAsync(Uri endpoint, CancellationToken ct);
}

internal sealed class UnsubscribeSender(HttpClient client) : IUnsubscribeSender, IDisposable
{
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null,
        MaxResponseDrainSize = 0,
        ConnectCallback = (context, ct) => PublicDestinationPolicy.ConnectAsync(context.DnsEndPoint, ct)
    };

    public async Task<CleanupUnsubscribeOutcome> SendAsync(Uri endpoint, CancellationToken ct)
    {
        if (!InboxUnsubscribe.TryNormalize(endpoint, out var target))
        {
            return CleanupUnsubscribeOutcome.Blocked;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = new ByteArrayContent(Encoding.ASCII.GetBytes(OneClickUnsubscribe.Form))
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        try
        {
            // Only the status matters. Do not follow redirects, read response bodies, or log transport exceptions.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode ? CleanupUnsubscribeOutcome.Succeeded
                : response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500
                    ? CleanupUnsubscribeOutcome.Attempting
                    : CleanupUnsubscribeOutcome.Failed;
        }
        catch (HttpRequestException ex) when (ex.InnerException is DestinationBlockedException)
        {
            return CleanupUnsubscribeOutcome.Blocked;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return CleanupUnsubscribeOutcome.Attempting;
        }
    }

    public void Dispose() => client.Dispose();
}
