using System.Net;
using Google.Apis.Gmail.v1;
using Google.Apis.Gmail.v1.Data;
using Google.Apis.Requests;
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
        if (provider != ConnectedAccountProviders.Google
            || destinationId is not (CleanupGrouping.GmailArchive or CleanupGrouping.GmailTrash))
        {
            throw NotAllowed(destinationId);
        }
        return await GmailMoveAsync(client, accessToken, messageId, destinationId, ct);
    }

    // The Gmail SDK builds the label check and the write, and GoogleSdkSession sends each once through this client: the
    // SDK's own retrying transport is never used.
    private static async Task<CleanupWriteResult> GmailMoveAsync(HttpClient client, string accessToken, string messageId,
        string destinationId, CancellationToken ct)
    {
        ValidateMessageId(messageId);
        var messages = GoogleSdkSession.Gmail.Users.Messages;
        if (destinationId == CleanupGrouping.GmailTrash)
        {
            // The synced copy may be stale: only trash mail that is still in the Gmail Inbox.
            var labels = messages.Get(GmailUser, messageId);
            labels.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Minimal;
            var check = await SendAsync(() => GoogleSdkSession.SendRawAsync(client, labels, accessToken, ct), ct);
            if (check.Result != CleanupWriteResult.Moved)
            {
                // The read changed nothing, so an ambiguous read is a plain failure.
                return check.Result == CleanupWriteResult.Unknown ? CleanupWriteResult.Failed : check.Result;
            }
            if (Decode(check.Body) is not { } current)
            {
                return CleanupWriteResult.Failed;
            }
            if (current.LabelIds?.Contains("INBOX") != true)
            {
                return CleanupWriteResult.NotInInbox;
            }
        }

        IClientServiceRequest<Message> write = destinationId == CleanupGrouping.GmailArchive
            ? messages.Modify(new ModifyMessageRequest { RemoveLabelIds = ["INBOX"] }, GmailUser, messageId)
            : messages.Trash(GmailUser, messageId);
        var result = await SendAsync(() => GoogleSdkSession.SendRawAsync(client, write, accessToken, ct), ct);
        // A success the SDK can't read as the changed message doesn't confirm the move, and it isn't safe to retry.
        return result.Result == CleanupWriteResult.Moved && Decode(result.Body) is null ? CleanupWriteResult.Unknown : result.Result;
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

    private const string GmailUser = "me";

    private static Message? Decode(string body)
    {
        try
        {
            return GoogleSdkSession.Decode<Message>(GoogleSdkSession.Gmail, body);
        }
        catch (GooglePayloadException)
        {
            return null;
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
}
