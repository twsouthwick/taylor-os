namespace TayOs.Services;

/// <summary>
/// App-local mailbox capability surface for one owner and one specific mailbox. These are ordinary
/// in-process methods (not MCP tool endpoints) that Razor components / agents call directly; no
/// separate mailbox server exists. Instances are created per-mailbox via <see cref="MailboxToolsFactory"/>
/// rather than resolved as a single ambient DI singleton, so which mailbox an agent operates on
/// is always an explicit constructor parameter instead of implicit global state.
/// </summary>
public sealed class MailboxTools
{
    private readonly MailboxAuthService _authService;
    private readonly MailboxOperationService _operationService;
    private readonly Guid _ownerId;

    public MailboxTools(MailboxAuthService authService, MailboxOperationService operationService, Guid ownerId, string mailboxAlias)
    {
        if (string.IsNullOrWhiteSpace(mailboxAlias))
        {
            throw new ArgumentException("A mailbox alias is required.", nameof(mailboxAlias));
        }

        _authService = authService;
        _operationService = operationService;
        _ownerId = ownerId;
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
        return MailboxGraphLocalFunctions.ListMessagesAsync(_authService, _ownerId, MailboxAlias, top, folder, cancellationToken);
    }

    public Task<string> SummarizeMessageAsync(string messageId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return Task.FromResult("{\"message\":\"messageId is required\"}");
        }

        return MailboxGraphLocalFunctions.SummarizeMessageAsync(_authService, _ownerId, MailboxAlias, messageId, cancellationToken);
    }

    public Task<string> CreateFolderAsync(string displayName, string? parentFolderId = null, CancellationToken cancellationToken = default)
    {
        return MailboxGraphLocalFunctions.CreateFolderAsync(_authService, _ownerId, MailboxAlias, displayName, parentFolderId, cancellationToken);
    }

    public Task<string> RenameFolderAsync(string folderId, string newDisplayName, CancellationToken cancellationToken = default)
    {
        return MailboxGraphLocalFunctions.RenameFolderAsync(_authService, _ownerId, MailboxAlias, folderId, newDisplayName, cancellationToken);
    }

    public string PrepareReview(string folder = "Inbox", int messageCount = 10, string action = "review")
    {
        return _operationService.PrepareReview(_ownerId, MailboxAlias, folder, messageCount, action);
    }

    public string PrepareBatchMove(IReadOnlyList<string> messageIds, string destinationFolderId, string folder = "Inbox")
    {
        return _operationService.PrepareBatchMove(_ownerId, MailboxAlias, folder, messageIds, destinationFolderId);
    }

    public string PrepareBatchDelete(IReadOnlyList<string> messageIds, string folder = "Inbox")
    {
        return _operationService.PrepareBatchDelete(_ownerId, MailboxAlias, folder, messageIds);
    }

    public string PrepareFolderDelete(string folderId, string folderDisplayName)
    {
        return _operationService.PrepareFolderDelete(_ownerId, MailboxAlias, folderId, folderDisplayName);
    }

    public Task<string> ConfirmReviewAsync(string operationId, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        return _operationService.ConfirmReviewAsync(_ownerId, operationId, MailboxAlias, dryRun, cancellationToken);
    }

    public string CancelOperation(string operationId)
    {
        return _operationService.CancelOperation(_ownerId, operationId);
    }
}

