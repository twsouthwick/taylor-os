using System.Text.Json;
using Microsoft.Graph;
using Microsoft.Graph.Models;

namespace TayOs.Services;

internal static class MailboxGraphLocalFunctions
{
    public static string GetMailboxStatus(MailboxAuthService authService, string mailboxAlias)
    {
        var configured = authService.IsGraphConfigured();

        return JsonSerializer.Serialize(new
        {
            selectedMailbox = mailboxAlias,
            graphClientConfigured = configured,
            status = configured ? "ready" : "requires-config",
            message = configured
                ? "Mailbox selection is ready for Graph-based operations."
                : "Set GRAPH_CLIENT_ID and GRAPH_TENANT_ID before invoking Graph commands."
        });
    }

    public static async Task<string> ListMessagesAsync(MailboxAuthService authService, Guid ownerId, string mailboxAlias, int top, string folder, CancellationToken cancellationToken)
    {
        var graphClient = authService.CreateGraphClient(ownerId, mailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        var messages = await graphClient.Me.Messages.GetAsync(requestConfiguration =>
        {
            requestConfiguration.QueryParameters.Top = top;
            requestConfiguration.QueryParameters.Select = new[]
            {
                "id",
                "subject",
                "from",
                "receivedDateTime",
                "isRead",
                "importance",
                "bodyPreview"
            };
        }, cancellationToken);

        var payload = messages?.Value ?? [];
        return JsonSerializer.Serialize(payload.Select(message => new
        {
            id = message.Id,
            subject = message.Subject,
            from = message.From?.EmailAddress?.Address,
            receivedDateTime = message.ReceivedDateTime,
            isRead = message.IsRead,
            importance = message.Importance,
            bodyPreview = message.BodyPreview ?? string.Empty
        }));
    }

    public static async Task<string> SummarizeMessageAsync(MailboxAuthService authService, Guid ownerId, string mailboxAlias, string messageId, CancellationToken cancellationToken)
    {
        var graphClient = authService.CreateGraphClient(ownerId, mailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        var message = await graphClient.Me.Messages[messageId].GetAsync(requestConfiguration =>
        {
            requestConfiguration.QueryParameters.Select = new[]
            {
                "id",
                "subject",
                "from",
                "receivedDateTime",
                "bodyPreview",
                "conversationId"
            };
        }, cancellationToken);

        if (message is null)
        {
            return JsonSerializer.Serialize(new { message = "No message found for the given ID.", messageId });
        }

        return JsonSerializer.Serialize(new
        {
            id = message.Id,
            subject = message.Subject,
            from = message.From?.EmailAddress?.Address,
            receivedDateTime = message.ReceivedDateTime,
            summary = $"Thread {message.ConversationId ?? messageId} includes a message with subject '{message.Subject ?? "(no subject)"}'.",
            bodyPreview = message.BodyPreview
        });
    }

    public static async Task<string> CreateFolderAsync(MailboxAuthService authService, Guid ownerId, string mailboxAlias, string displayName, string? parentFolderId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return JsonSerializer.Serialize(new { message = "displayName is required." });
        }

        var graphClient = authService.CreateGraphClient(ownerId, mailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        var newFolder = new MailFolder { DisplayName = displayName };
        var created = string.IsNullOrWhiteSpace(parentFolderId)
            ? await graphClient.Me.MailFolders.PostAsync(newFolder, cancellationToken: cancellationToken)
            : await graphClient.Me.MailFolders[parentFolderId].ChildFolders.PostAsync(newFolder, cancellationToken: cancellationToken);

        return JsonSerializer.Serialize(new
        {
            id = created?.Id,
            displayName = created?.DisplayName,
            parentFolderId = created?.ParentFolderId
        });
    }

    public static async Task<string> RenameFolderAsync(MailboxAuthService authService, Guid ownerId, string mailboxAlias, string folderId, string newDisplayName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(folderId) || string.IsNullOrWhiteSpace(newDisplayName))
        {
            return JsonSerializer.Serialize(new { message = "folderId and newDisplayName are required." });
        }

        var graphClient = authService.CreateGraphClient(ownerId, mailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        var updated = await graphClient.Me.MailFolders[folderId].PatchAsync(
            new MailFolder { DisplayName = newDisplayName },
            cancellationToken: cancellationToken);

        return JsonSerializer.Serialize(new { id = updated?.Id, displayName = updated?.DisplayName });
    }
}
