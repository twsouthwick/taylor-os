using System.Net;
using Google.Apis.Gmail.v1;
using Google.Apis.Gmail.v1.Data;
using Google.Apis.Requests;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Graph.Me.MailFolders.Item.Messages.Item.Move;

namespace TayOs.Services;

internal enum CleanupWriteResult { Moved, NotFound, NotInInbox, ReconnectRequired, Throttled, Failed, Unknown }

/// <summary>
/// Moves one confirmed message for cleanup in one provider's mailbox. It is the only provider write Taylor OS makes: an
/// Outlook move to Archive or Deleted Items, or a Gmail archive (remove the INBOX label) or move to Trash. It never sends,
/// and never permanently deletes. Each provider registers its writer keyed by its provider ID, and its
/// <see cref="IMailMoveFeature"/> uses it.
/// </summary>
internal interface IMailboxCleanupWriter
{
    Task<CleanupWriteResult> MoveAsync(HttpClient client, string accessToken, string messageId, string destinationId, CancellationToken ct);
}

/// <summary>Outlook cleanup moves through Microsoft Graph.</summary>
internal sealed class GraphMailboxCleanupWriter : IMailboxCleanupWriter
{
    // The Microsoft Graph SDK sends the Outlook move once: the client has no SDK retry middleware and a claims challenge
    // returns its 401 rather than re-sending the move.
    public async Task<CleanupWriteResult> MoveAsync(HttpClient client, string accessToken, string messageId,
        string destinationId, CancellationToken ct)
    {
        MailboxCleanupWriter.ValidateMessageId(messageId);
        if (destinationId is not (CleanupGrouping.OutlookArchive or CleanupGrouping.OutlookDeletedItems))
        {
            throw MailboxCleanupWriter.NotAllowed(destinationId);
        }
        var graph = new GraphSdkSession(client, accessToken);
        // Inbox-scoped, so a message the owner already filed elsewhere isn't found and can't be moved again.
        var request = graph.Client.Me.MailFolders["inbox"].Messages[messageId].Move
            .ToPostRequestInformation(new MovePostRequestBody { DestinationId = destinationId });
        request.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
        return (await MailboxCleanupWriter.SendAsync(() => graph.SendRawAsync(request, ct), ct)).Result;
    }
}

/// <summary>Gmail cleanup archives and moves to Trash.</summary>
internal sealed class GmailMailboxCleanupWriter : IMailboxCleanupWriter
{
    private const string GmailUser = "me";

    // The Gmail SDK builds the label check and the write, and GoogleSdkSession sends each once through this client: the
    // SDK's own retrying transport is never used.
    public async Task<CleanupWriteResult> MoveAsync(HttpClient client, string accessToken, string messageId,
        string destinationId, CancellationToken ct)
    {
        MailboxCleanupWriter.ValidateMessageId(messageId);
        if (destinationId is not (CleanupGrouping.GmailArchive or CleanupGrouping.GmailTrash))
        {
            throw MailboxCleanupWriter.NotAllowed(destinationId);
        }
        var messages = GoogleSdkSession.Gmail.Users.Messages;
        if (destinationId == CleanupGrouping.GmailTrash)
        {
            // The synced copy may be stale: only trash mail that is still in the Gmail Inbox.
            var labels = messages.Get(GmailUser, messageId);
            labels.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Minimal;
            var check = await MailboxCleanupWriter.SendAsync(() => GoogleSdkSession.SendRawAsync(client, labels, accessToken, ct), ct);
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
        var result = await MailboxCleanupWriter.SendAsync(() => GoogleSdkSession.SendRawAsync(client, write, accessToken, ct), ct);
        // A success the SDK can't read as the changed message doesn't confirm the move, and it isn't safe to retry.
        return result.Result == CleanupWriteResult.Moved && Decode(result.Body) is null ? CleanupWriteResult.Unknown : result.Result;
    }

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
}

/// <summary>The cleanup scopes and the send and validation rules both providers' cleanup writers share.</summary>
internal static class MailboxCleanupWriter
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

    /// <summary>Registers each provider's cleanup writer under its provider ID.</summary>
    public static IServiceCollection AddMailboxCleanupWriters(IServiceCollection services)
    {
        services.TryAddKeyedSingleton<IMailboxCleanupWriter, GraphMailboxCleanupWriter>(ConnectedAccountProviders.Graph);
        services.TryAddKeyedSingleton<IMailboxCleanupWriter, GmailMailboxCleanupWriter>(ConnectedAccountProviders.Google);
        return services;
    }

    // Moved means a 2xx response. The response is buffered within the client's timeout and size limit.
    internal static async Task<(CleanupWriteResult Result, string Body)> SendAsync(Func<Task<HttpResponseMessage>> send,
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

    internal static void ValidateMessageId(string messageId)
    {
        if (string.IsNullOrEmpty(messageId) || messageId.Length > 512)
        {
            throw new ArgumentException("A provider message ID is required.", nameof(messageId));
        }
    }

    internal static ArgumentOutOfRangeException NotAllowed(string destinationId) =>
        new(nameof(destinationId), "Cleanup can only archive or move mail to Deleted Items or Trash.");
}
