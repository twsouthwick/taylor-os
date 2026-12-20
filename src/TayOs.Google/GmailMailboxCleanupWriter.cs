using Google.Apis.Gmail.v1;
using Google.Apis.Gmail.v1.Data;
using Google.Apis.Requests;

namespace TayOs.Google;

/// <summary>Gmail cleanup archives and moves to Trash.</summary>
internal sealed class GmailMailboxCleanupWriter : IMailboxCleanupWriter
{
    private const string GmailUser = "me";

    // The Gmail SDK builds the label check and the write, and GoogleSdkSession sends each once through this client: the
    // SDK's own retrying transport is never used.
    public async Task<CleanupWriteResult> MoveAsync(HttpClient client, string accessToken, string messageId,
        string destinationId, CancellationToken ct)
    {
        MailMoveHttp.ValidateMessageId(messageId);
        if (destinationId is not (GmailCleanupDestination.Archive or GmailCleanupDestination.Trash))
        {
            throw MailMoveHttp.NotAllowed(destinationId);
        }
        var messages = GoogleSdkSession.Gmail.Users.Messages;
        if (destinationId == GmailCleanupDestination.Trash)
        {
            // The synced copy may be stale: only trash mail that is still in the Gmail Inbox.
            var labels = messages.Get(GmailUser, messageId);
            labels.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Minimal;
            var check = await MailMoveHttp.SendAsync(() => GoogleSdkSession.SendRawAsync(client, labels, accessToken, ct), ct);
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

        IClientServiceRequest<Message> write = destinationId == GmailCleanupDestination.Archive
            ? messages.Modify(new ModifyMessageRequest { RemoveLabelIds = ["INBOX"] }, GmailUser, messageId)
            : messages.Trash(GmailUser, messageId);
        var result = await MailMoveHttp.SendAsync(() => GoogleSdkSession.SendRawAsync(client, write, accessToken, ct), ct);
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
