using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Graph.Me.MailFolders.Item.Messages.Item.Move;
using TayOs.Google;

namespace TayOs.Services;

/// <summary>Outlook cleanup moves through Microsoft Graph.</summary>
internal sealed class GraphMailboxCleanupWriter : IMailboxCleanupWriter
{
    // The Microsoft Graph SDK sends the Outlook move once: the client has no SDK retry middleware and a claims challenge
    // returns its 401 rather than re-sending the move.
    public async Task<CleanupWriteResult> MoveAsync(HttpClient client, string accessToken, string messageId,
        string destinationId, CancellationToken ct)
    {
        MailMoveHttp.ValidateMessageId(messageId);
        if (destinationId is not (CleanupGrouping.OutlookArchive or CleanupGrouping.OutlookDeletedItems))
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

/// <summary>The cleanup scopes and the Outlook cleanup writer registration.</summary>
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
            ConnectedAccountScopeUse.Cleanup, GoogleAccountProvider.MailCleanupScope);

    /// <summary>Registers the Outlook cleanup writer under its provider ID.</summary>
    public static IServiceCollection AddMailboxCleanupWriters(IServiceCollection services)
    {
        services.TryAddKeyedSingleton<IMailboxCleanupWriter, GraphMailboxCleanupWriter>(ConnectedAccountProviders.Graph);
        return services;
    }
}
