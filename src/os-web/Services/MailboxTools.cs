namespace TayOs.Services;

/// <summary>
/// App-local mailbox capability surface for one specific mailbox. These are ordinary in-process
/// methods (not MCP tool endpoints) that Razor components / agents call directly; no separate
/// mailbox server exists. Instances are created per-mailbox via <see cref="MailboxToolsFactory"/>
/// rather than resolved as a single ambient DI singleton, so which mailbox an agent operates on
/// is always an explicit constructor parameter instead of implicit global state.
/// </summary>
public sealed class MailboxTools
{
    private readonly MailboxAuthService _authService;
    private readonly MailboxOperationService _operationService;

    public MailboxTools(MailboxAuthService authService, MailboxOperationService operationService, string mailboxAlias)
    {
        if (string.IsNullOrWhiteSpace(mailboxAlias))
        {
            throw new ArgumentException("A mailbox alias is required.", nameof(mailboxAlias));
        }

        _authService = authService;
        _operationService = operationService;
        MailboxAlias = mailboxAlias;
    }

    /// <summary>The mailbox this instance operates on; fixed for its lifetime.</summary>
    public string MailboxAlias { get; }

    public string MailboxStatus()
    {
        return MailboxGraphLocalFunctions.GetMailboxStatus(_authService, MailboxAlias);
    }

    public Task<string> ListMessagesAsync(int top = 10, string folder = "Inbox", CancellationToken cancellationToken = default)
    {
        return MailboxGraphLocalFunctions.ListMessagesAsync(_authService, MailboxAlias, top, folder, cancellationToken);
    }

    public Task<string> SummarizeMessageAsync(string messageId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return Task.FromResult("{\"message\":\"messageId is required\"}");
        }

        return MailboxGraphLocalFunctions.SummarizeMessageAsync(_authService, MailboxAlias, messageId, cancellationToken);
    }

    public Task<string> CreateFolderAsync(string displayName, string? parentFolderId = null, CancellationToken cancellationToken = default)
    {
        return MailboxGraphLocalFunctions.CreateFolderAsync(_authService, MailboxAlias, displayName, parentFolderId, cancellationToken);
    }

    public Task<string> RenameFolderAsync(string folderId, string newDisplayName, CancellationToken cancellationToken = default)
    {
        return MailboxGraphLocalFunctions.RenameFolderAsync(_authService, MailboxAlias, folderId, newDisplayName, cancellationToken);
    }

    public string PrepareReview(string folder = "Inbox", int messageCount = 10, string action = "review")
    {
        return _operationService.PrepareReview(MailboxAlias, folder, messageCount, action);
    }

    public string PrepareBatchMove(IReadOnlyList<string> messageIds, string destinationFolderId, string folder = "Inbox")
    {
        return _operationService.PrepareBatchMove(MailboxAlias, folder, messageIds, destinationFolderId);
    }

    public string PrepareBatchDelete(IReadOnlyList<string> messageIds, string folder = "Inbox")
    {
        return _operationService.PrepareBatchDelete(MailboxAlias, folder, messageIds);
    }

    public string PrepareFolderDelete(string folderId, string folderDisplayName)
    {
        return _operationService.PrepareFolderDelete(MailboxAlias, folderId, folderDisplayName);
    }

    public Task<string> ConfirmReviewAsync(string operationId, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        return _operationService.ConfirmReviewAsync(operationId, MailboxAlias, dryRun, cancellationToken);
    }

    public string CancelOperation(string operationId)
    {
        return _operationService.CancelOperation(operationId);
    }
}

