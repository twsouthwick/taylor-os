using Microsoft.Graph.Me.MailFolders.Item.Messages.Item.Move;

namespace TayOs.Providers.Microsoft;

/// <summary>Outlook cleanup moves through Microsoft Graph.</summary>
internal sealed class GraphMailboxCleanupWriter : IMailboxCleanupWriter
{
    // The Microsoft Graph SDK sends the Outlook move once: the client has no SDK retry middleware and a claims challenge
    // returns its 401 rather than re-sending the move.
    public async Task<CleanupWriteResult?> MoveAsync(HttpClient client, string accessToken, string messageId,
        string? sourceFolderId, string destinationId, Func<CancellationToken, Task<bool>> reauthorize, CancellationToken ct)
    {
        MailMoveHttp.ValidateMessageId(messageId);
        MailMoveHttp.ValidateSourceFolderId(sourceFolderId);
        if (destinationId is not (OutlookCleanupDestination.Archive or OutlookCleanupDestination.DeletedItems))
        {
            throw MailMoveHttp.NotAllowed(destinationId);
        }
        var graph = new GraphSdkSession(client, accessToken);
        // A message filed elsewhere isn't found in this folder. Never retry against the whole mailbox.
        var request = graph.Client.Me.MailFolders[sourceFolderId ?? "inbox"].Messages[messageId].Move
            .ToPostRequestInformation(new MovePostRequestBody { DestinationId = destinationId });
        request.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
        var (result, _) = await MailMoveHttp.SendAsync(() => graph.SendRawAsync(request, ct), ct);
        return result == CleanupWriteResult.NotFound ? CleanupWriteResult.NotInExpectedFolder : result;
    }
}
