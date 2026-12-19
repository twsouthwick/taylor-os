using System.Text.Json;
using TayOs.Data;

namespace TayOs.Components.Panes.Mail;

/// <summary>
/// App-local mailbox capability surface for one of the current user's mailboxes. These are ordinary
/// in-process methods (not MCP tool endpoints) that Razor components / agents call directly; no
/// separate mailbox server exists. Instances are created per-mailbox via <see cref="MailboxToolsFactory"/>
/// rather than resolved as a single ambient DI singleton, so which mailbox an agent operates on
/// is always an explicit constructor parameter instead of implicit global state.
/// </summary>
public sealed class MailboxTools
{
    private readonly IMailboxOperationStore _operationService;

    public MailboxTools(IMailboxOperationStore operationService, string mailboxAlias)
    {
        if (string.IsNullOrWhiteSpace(mailboxAlias))
        {
            throw new ArgumentException("A mailbox alias is required.", nameof(mailboxAlias));
        }

        _operationService = operationService;
        MailboxAlias = mailboxAlias;
    }

    /// <summary>The mailbox this instance operates on; fixed for its lifetime.</summary>
    public string MailboxAlias { get; }

    public string MailboxStatus()
    {
        return $"Selected {MailboxAlias} for sample jobs. Manage hosted connections in Accounts.";
    }

    public Task<string> ListMessagesAsync(int top = 10, string folder = "Inbox", CancellationToken cancellationToken = default)
    {
        return Task.FromResult(MailboxOperationResponses.LiveMailboxUnavailable(MailboxAlias));
    }

    public Task<string> SummarizeMessageAsync(string messageId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return Task.FromResult("{\"message\":\"messageId is required\"}");
        }

        return Task.FromResult(MailboxOperationResponses.LiveMailboxUnavailable(MailboxAlias));
    }

    public Task<string> CreateFolderAsync(string displayName, string? parentFolderId = null, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(MailboxOperationResponses.LiveMailboxUnavailable(MailboxAlias));
    }

    public Task<string> RenameFolderAsync(string folderId, string newDisplayName, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(MailboxOperationResponses.LiveMailboxUnavailable(MailboxAlias));
    }

    public Task<string> PrepareReviewAsync(string folder = "Inbox", int messageCount = 10, string action = "review",
        CancellationToken cancellationToken = default)
    {
        return _operationService.PrepareReviewAsync(MailboxAlias, folder, messageCount, action, cancellationToken);
    }

    public Task<string> PrepareBatchMoveAsync(IReadOnlyList<string> messageIds, string destinationFolderId, string folder = "Inbox",
        CancellationToken cancellationToken = default)
    {
        return _operationService.PrepareBatchMoveAsync(MailboxAlias, folder, messageIds, destinationFolderId, cancellationToken);
    }

    public Task<string> PrepareBatchDeleteAsync(IReadOnlyList<string> messageIds, string folder = "Inbox",
        CancellationToken cancellationToken = default)
    {
        return _operationService.PrepareBatchDeleteAsync(MailboxAlias, folder, messageIds, cancellationToken);
    }

    public Task<string> PrepareFolderDeleteAsync(string folderId, string folderDisplayName, CancellationToken cancellationToken = default)
    {
        return _operationService.PrepareFolderDeleteAsync(MailboxAlias, folderId, folderDisplayName, cancellationToken);
    }

    public Task<string> ConfirmReviewAsync(string operationId, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        return _operationService.ConfirmReviewAsync(operationId, MailboxAlias, dryRun, cancellationToken);
    }

    public Task<string> CancelOperationAsync(string operationId, CancellationToken cancellationToken = default)
    {
        return _operationService.CancelOperationAsync(operationId, cancellationToken);
    }
}

