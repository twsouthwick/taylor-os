using Microsoft.Graph.Me.MailFolders.Item.Messages.Item.Move;

namespace TayOs.Providers.Microsoft;

/// <summary>Outlook cleanup moves through Microsoft Graph.</summary>
internal sealed class GraphMailboxCleanupWriter : IMailboxCleanupWriter
{
    // The Microsoft Graph SDK sends the Outlook move once: the client has no SDK retry middleware and a claims challenge
    // returns its 401 rather than re-sending the move.
    public async Task<CleanupWriteResult> MoveAsync(HttpClient client, string accessToken, string messageId,
        string destinationId, CancellationToken ct)
    {
        MailMoveHttp.ValidateMessageId(messageId);
        if (destinationId is not (OutlookCleanupDestination.Archive or OutlookCleanupDestination.DeletedItems))
        {
            throw MailMoveHttp.NotAllowed(destinationId);
        }
        var graph = new GraphSdkSession(client, accessToken);
        // Inbox-scoped, so a message the owner already filed elsewhere isn't found and can't be moved again.
        var request = graph.Client.Me.MailFolders["inbox"].Messages[messageId].Move
            .ToPostRequestInformation(new MovePostRequestBody { DestinationId = destinationId });
        request.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
        return (await MailMoveHttp.SendAsync(() => graph.SendRawAsync(request, ct), ct)).Result;
    }
}
