using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace TayOs.Services;

internal enum CleanupWriteResult { Moved, NotFound, ReconnectRequired, Throttled, Failed, Unknown }

/// <summary>
/// Moves one confirmed message for cleanup. It is the only provider write Taylor OS makes: an Outlook move to Archive or
/// Deleted Items, or a Gmail archive (remove the INBOX label) or move to Trash. It never sends, and never permanently deletes.
/// </summary>
internal interface IMailboxCleanupWriter
{
    Task<CleanupWriteResult> MoveAsync(HttpClient client, string provider, string accessToken, string messageId, string destinationId,
        CancellationToken ct);
}

internal sealed class MailboxCleanupWriter : IMailboxCleanupWriter
{
    internal const string GraphMessages = "https://graph.microsoft.com/v1.0/me/messages/";

    public async Task<CleanupWriteResult> MoveAsync(HttpClient client, string provider, string accessToken, string messageId,
        string destinationId, CancellationToken ct)
    {
        using var request = Build(provider, messageId, destinationId);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // The request may have reached the provider, so the move is neither confirmed nor safe to retry.
            return CleanupWriteResult.Unknown;
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is >= 200 and <= 299)
            {
                return CleanupWriteResult.Moved;
            }
            var error = status == 403 ? await ReadErrorAsync(response, ct) : "";
            return response.StatusCode switch
            {
                HttpStatusCode.NotFound => CleanupWriteResult.NotFound,
                HttpStatusCode.TooManyRequests => CleanupWriteResult.Throttled,
                HttpStatusCode.Forbidden when error.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase) => CleanupWriteResult.Throttled,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => CleanupWriteResult.ReconnectRequired,
                HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => CleanupWriteResult.Unknown,
                _ => CleanupWriteResult.Failed
            };
        }
    }

    internal static HttpRequestMessage Build(string provider, string messageId, string destinationId)
    {
        if (string.IsNullOrEmpty(messageId) || messageId.Length > 512)
        {
            throw new ArgumentException("A provider message ID is required.", nameof(messageId));
        }
        var id = Uri.EscapeDataString(messageId);
        return (provider, destinationId) switch
        {
            (ConnectedAccountProviders.Graph, CleanupGrouping.OutlookArchive or CleanupGrouping.OutlookDeletedItems) =>
                GraphMove(id, destinationId),
            (ConnectedAccountProviders.Google, CleanupGrouping.GmailArchive) =>
                new HttpRequestMessage(HttpMethod.Post, $"{GmailInboxReader.Api}messages/{id}/modify")
                {
                    Content = JsonContent.Create(new { removeLabelIds = new[] { "INBOX" } })
                },
            (ConnectedAccountProviders.Google, CleanupGrouping.GmailTrash) =>
                new HttpRequestMessage(HttpMethod.Post, $"{GmailInboxReader.Api}messages/{id}/trash"),
            _ => throw new ArgumentOutOfRangeException(nameof(destinationId), "Cleanup can only archive or move mail to Deleted Items or Trash.")
        };
    }

    private static HttpRequestMessage GraphMove(string id, string destinationId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{GraphMessages}{id}/move")
        {
            Content = JsonContent.Create(new { destinationId })
        };
        request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
        return request;
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return text.Length > 4096 ? text[..4096] : text;
        }
        catch (HttpRequestException)
        {
            return "";
        }
    }
}
