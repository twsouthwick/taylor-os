using System.Text.Json;
using Microsoft.Graph;
using Microsoft.Graph.Models;

namespace TayOs.Services;

internal static class MailboxGraphLocalFunctions
{
    public static string GetMailboxStatus(MailboxAuthService authService, MailboxSelectionState selectionState, string? alias = null)
    {
        ApplySelection(selectionState, alias);

        var configured = authService.IsGraphConfigured();

        return JsonSerializer.Serialize(new
        {
            selectedMailbox = ResolveAlias(selectionState),
            provider = selectionState.Provider,
            graphClientConfigured = configured,
            status = configured ? "ready" : "requires-config",
            message = configured
                ? "Mailbox selection is ready for Graph-based operations."
                : "Set GRAPH_CLIENT_ID and GRAPH_TENANT_ID before invoking Graph commands."
        });
    }

    public static async Task<string> ListMessagesAsync(MailboxAuthService authService, MailboxSelectionState selectionState, int top, string folder, string? alias, CancellationToken cancellationToken)
    {
        ApplySelection(selectionState, alias);

        var graphClient = authService.CreateGraphClient(ResolveAlias(selectionState), out var errorResult);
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

    public static async Task<string> SummarizeMessageAsync(MailboxAuthService authService, MailboxSelectionState selectionState, string messageId, string? alias, CancellationToken cancellationToken)
    {
        ApplySelection(selectionState, alias);

        var graphClient = authService.CreateGraphClient(ResolveAlias(selectionState), out var errorResult);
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

    public static async Task<string> CreateFolderAsync(MailboxAuthService authService, MailboxSelectionState selectionState, string displayName, string? parentFolderId, string? alias, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return JsonSerializer.Serialize(new { message = "displayName is required." });
        }

        ApplySelection(selectionState, alias);

        var graphClient = authService.CreateGraphClient(ResolveAlias(selectionState), out var errorResult);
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

    public static async Task<string> RenameFolderAsync(MailboxAuthService authService, MailboxSelectionState selectionState, string folderId, string newDisplayName, string? alias, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(folderId) || string.IsNullOrWhiteSpace(newDisplayName))
        {
            return JsonSerializer.Serialize(new { message = "folderId and newDisplayName are required." });
        }

        ApplySelection(selectionState, alias);

        var graphClient = authService.CreateGraphClient(ResolveAlias(selectionState), out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        var updated = await graphClient.Me.MailFolders[folderId].PatchAsync(
            new MailFolder { DisplayName = newDisplayName },
            cancellationToken: cancellationToken);

        return JsonSerializer.Serialize(new { id = updated?.Id, displayName = updated?.DisplayName });
    }

    internal static string ResolveAlias(MailboxSelectionState selectionState)
    {
        return string.IsNullOrWhiteSpace(selectionState.SelectedAlias) ? "workiq" : selectionState.SelectedAlias;
    }

    internal static void ApplySelection(MailboxSelectionState selectionState, string? alias)
    {
        if (!string.IsNullOrWhiteSpace(alias))
        {
            selectionState.SelectedAlias = alias;
            selectionState.UpdatedAtUtc = DateTimeOffset.UtcNow;
        }
    }
}
