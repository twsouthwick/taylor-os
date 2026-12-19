using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Graph.Me.MailFolders.Item.Messages.Item.Move;

namespace TayOs.Services;

internal enum CleanupWriteResult { Moved, NotFound, NotInInbox, ReconnectRequired, Throttled, Failed, Unknown }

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
    /// <summary>
    /// Moving mail needs write access, requested only when the owner enables cleanup for a connection. Mail.ReadWrite never
    /// sends (Mail.Send); gmail.modify changes labels and moves mail to Trash, but can't send or permanently delete.
    /// </summary>
    public static IServiceCollection AddConnectedAccountScopes(IServiceCollection services) => services
        .AddConnectedAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Mail,
            ConnectedAccountScopeUse.Cleanup, "Mail.ReadWrite")
        .AddConnectedAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountCapabilities.Mail,
            ConnectedAccountScopeUse.Cleanup, "https://www.googleapis.com/auth/gmail.modify");

    public async Task<CleanupWriteResult> MoveAsync(HttpClient client, string provider, string accessToken, string messageId,
        string destinationId, CancellationToken ct)
    {
        if (provider == ConnectedAccountProviders.Graph)
        {
            return await GraphMoveAsync(client, accessToken, messageId, destinationId, ct);
        }
        using var request = Build(provider, messageId, destinationId);
        if (provider == ConnectedAccountProviders.Google && destinationId == CleanupGrouping.GmailTrash)
        {
            // The synced copy may be stale: only trash mail that is still in the Gmail Inbox.
            using var labels = GmailLabels(messageId);
            var check = await SendAsync(client, labels, accessToken, ct);
            if (check.Result != CleanupWriteResult.Moved)
            {
                // The read changed nothing, so an ambiguous read is a plain failure.
                return check.Result == CleanupWriteResult.Unknown ? CleanupWriteResult.Failed : check.Result;
            }
            if (!HasInboxLabel(check.Body))
            {
                return CleanupWriteResult.NotInInbox;
            }
        }
        return (await SendAsync(client, request, accessToken, ct)).Result;
    }

    // The Microsoft Graph SDK sends the Outlook move once: the client has no SDK retry middleware and a claims challenge
    // returns its 401 rather than re-sending the move.
    private static async Task<CleanupWriteResult> GraphMoveAsync(HttpClient client, string accessToken, string messageId,
        string destinationId, CancellationToken ct)
    {
        ValidateMessageId(messageId);
        if (destinationId is not (CleanupGrouping.OutlookArchive or CleanupGrouping.OutlookDeletedItems))
        {
            throw NotAllowed(destinationId);
        }
        var graph = new GraphSdkSession(client, accessToken);
        // Inbox-scoped, so a message the owner already filed elsewhere isn't found and can't be moved again.
        var request = graph.Client.Me.MailFolders["inbox"].Messages[messageId].Move
            .ToPostRequestInformation(new MovePostRequestBody { DestinationId = destinationId });
        request.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
        return (await SendAsync(() => graph.SendRawAsync(request, ct), ct)).Result;
    }

    private static Task<(CleanupWriteResult Result, string Body)> SendAsync(HttpClient client, HttpRequestMessage request,
        string accessToken, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return SendAsync(() => client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct), ct);
    }

    // Moved means a 2xx response. The response is buffered within the client's timeout and size limit.
    private static async Task<(CleanupWriteResult Result, string Body)> SendAsync(Func<Task<HttpResponseMessage>> send,
        CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await send();
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // The request may have reached the provider, so the move is neither confirmed nor safe to retry.
            return (CleanupWriteResult.Unknown, "");
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(ct);
            if (status is >= 200 and <= 299)
            {
                return (CleanupWriteResult.Moved, body);
            }
            return (response.StatusCode switch
            {
                HttpStatusCode.NotFound => CleanupWriteResult.NotFound,
                HttpStatusCode.TooManyRequests => CleanupWriteResult.Throttled,
                HttpStatusCode.Forbidden when body.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase) => CleanupWriteResult.Throttled,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => CleanupWriteResult.ReconnectRequired,
                // A timeout or server error may have reached the mailbox backend, so the outcome is unknown.
                HttpStatusCode.NotImplemented => CleanupWriteResult.Failed,
                HttpStatusCode.RequestTimeout => CleanupWriteResult.Unknown,
                _ when status >= 500 => CleanupWriteResult.Unknown,
                _ => CleanupWriteResult.Failed
            }, "");
        }
    }

    private static HttpRequestMessage GmailLabels(string messageId) =>
        new(HttpMethod.Get, $"{GmailInboxReader.Api}messages/{Uri.EscapeDataString(messageId)}?format=minimal");

    private static bool HasInboxLabel(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("labelIds", out var labels) && labels.ValueKind == JsonValueKind.Array
                && labels.EnumerateArray().Any(label => label.ValueKind == JsonValueKind.String && label.GetString() == "INBOX");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ValidateMessageId(string messageId)
    {
        if (string.IsNullOrEmpty(messageId) || messageId.Length > 512)
        {
            throw new ArgumentException("A provider message ID is required.", nameof(messageId));
        }
    }

    private static ArgumentOutOfRangeException NotAllowed(string destinationId) =>
        new(nameof(destinationId), "Cleanup can only archive or move mail to Deleted Items or Trash.");

    private static HttpRequestMessage Build(string provider, string messageId, string destinationId)
    {
        ValidateMessageId(messageId);
        var id = Uri.EscapeDataString(messageId);
        return (provider, destinationId) switch
        {
            (ConnectedAccountProviders.Google, CleanupGrouping.GmailArchive) =>
                new HttpRequestMessage(HttpMethod.Post, $"{GmailInboxReader.Api}messages/{id}/modify")
                {
                    Content = JsonContent.Create(new { removeLabelIds = new[] { "INBOX" } })
                },
            (ConnectedAccountProviders.Google, CleanupGrouping.GmailTrash) =>
                new HttpRequestMessage(HttpMethod.Post, $"{GmailInboxReader.Api}messages/{id}/trash"),
            _ => throw NotAllowed(destinationId)
        };
    }
}
