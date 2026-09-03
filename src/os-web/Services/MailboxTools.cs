namespace TayOs.Services;

/// <summary>
/// App-local mailbox capability surface. These are ordinary in-process methods (not MCP tool
/// endpoints) that Razor components call directly; no separate mailbox server exists.
/// </summary>
public sealed class MailboxTools
{
    private readonly MailboxAuthService _authService;
    private readonly MailboxSelectionState _selectionState;
    private readonly MailboxSelectionStore _selectionStore;
    private readonly MailboxOperationService _operationService;

    public MailboxTools(
        MailboxAuthService authService,
        MailboxSelectionState selectionState,
        MailboxSelectionStore selectionStore,
        MailboxOperationService operationService)
    {
        _authService = authService;
        _selectionState = selectionState;
        _selectionStore = selectionStore;
        _operationService = operationService;
    }

    public string MailboxStatus(string? mailboxAlias = null)
    {
        return MailboxGraphLocalFunctions.GetMailboxStatus(_authService, _selectionState, mailboxAlias);
    }

    public Task<string> ListMessagesAsync(int top = 10, string folder = "Inbox", string? mailboxAlias = null, CancellationToken cancellationToken = default)
    {
        return MailboxGraphLocalFunctions.ListMessagesAsync(_authService, _selectionState, top, folder, mailboxAlias, cancellationToken);
    }

    public Task<string> SummarizeMessageAsync(string messageId, string? mailboxAlias = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return Task.FromResult("{\"message\":\"messageId is required\"}");
        }

        return MailboxGraphLocalFunctions.SummarizeMessageAsync(_authService, _selectionState, messageId, mailboxAlias, cancellationToken);
    }

    public Task<string> CreateFolderAsync(string displayName, string? parentFolderId = null, string? mailboxAlias = null, CancellationToken cancellationToken = default)
    {
        return MailboxGraphLocalFunctions.CreateFolderAsync(_authService, _selectionState, displayName, parentFolderId, mailboxAlias, cancellationToken);
    }

    public Task<string> RenameFolderAsync(string folderId, string newDisplayName, string? mailboxAlias = null, CancellationToken cancellationToken = default)
    {
        return MailboxGraphLocalFunctions.RenameFolderAsync(_authService, _selectionState, folderId, newDisplayName, mailboxAlias, cancellationToken);
    }

    public string PrepareReview(string folder = "Inbox", int messageCount = 10, string action = "review", string? mailboxAlias = null)
    {
        return _operationService.PrepareReview(ResolveAlias(mailboxAlias), folder, messageCount, action);
    }

    public string PrepareBatchMove(IReadOnlyList<string> messageIds, string destinationFolderId, string folder = "Inbox", string? mailboxAlias = null)
    {
        return _operationService.PrepareBatchMove(ResolveAlias(mailboxAlias), folder, messageIds, destinationFolderId);
    }

    public string PrepareBatchDelete(IReadOnlyList<string> messageIds, string folder = "Inbox", string? mailboxAlias = null)
    {
        return _operationService.PrepareBatchDelete(ResolveAlias(mailboxAlias), folder, messageIds);
    }

    public string PrepareFolderDelete(string folderId, string folderDisplayName, string? mailboxAlias = null)
    {
        return _operationService.PrepareFolderDelete(ResolveAlias(mailboxAlias), folderId, folderDisplayName);
    }

    public Task<string> ConfirmReviewAsync(string operationId, string? mailboxAlias = null, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        return _operationService.ConfirmReviewAsync(operationId, mailboxAlias, dryRun, cancellationToken);
    }

    public string CancelOperation(string operationId)
    {
        return _operationService.CancelOperation(operationId);
    }

    public void SelectMailbox(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            throw new ArgumentException("Mailbox alias is required.", nameof(alias));
        }

        _selectionState.SelectedAlias = alias;
        _selectionState.UpdatedAtUtc = DateTimeOffset.UtcNow;

        // Persist the (non-secret) selection so it survives an app restart; Graph credentials
        // themselves are never touched here, only the user's explicit provider/alias choice.
        _selectionStore.Save(_selectionState);
    }

    private string ResolveAlias(string? mailboxAlias)
    {
        return string.IsNullOrWhiteSpace(mailboxAlias)
            ? MailboxGraphLocalFunctions.ResolveAlias(_selectionState)
            : mailboxAlias;
    }
}
