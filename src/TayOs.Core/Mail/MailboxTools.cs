using System.Text.Json;

namespace TayOs.Mail;

/// <summary>
/// Stores prepared mailbox operations bound to a mailbox + expiry, mirroring the JS extension's
/// prepare/confirm/cancel safety model: confirmations are rejected once a preview expires or
/// if they target a different mailbox. The hosted app only acknowledges reviews and dry runs;
/// it does not execute live writes. Postgres keeps the safety window across app restarts.
/// </summary>
public interface IMailboxOperationStore
{
    Task<string> PrepareReviewAsync(string mailboxAlias, string folder, int messageCount, string action = "review",
        CancellationToken cancellationToken = default);
    Task<string> PrepareBatchMoveAsync(string mailboxAlias, string folder, IReadOnlyList<string> messageIds, string destinationFolderId,
        CancellationToken cancellationToken = default);
    Task<string> PrepareBatchDeleteAsync(string mailboxAlias, string folder, IReadOnlyList<string> messageIds,
        CancellationToken cancellationToken = default);
    Task<string> PrepareFolderDeleteAsync(string mailboxAlias, string folderId, string folderDisplayName,
        CancellationToken cancellationToken = default);
    Task<string> ConfirmReviewAsync(string operationId, string? mailboxAlias, bool dryRun, CancellationToken cancellationToken = default);
    Task<string> CancelOperationAsync(string operationId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Persists the (non-secret) mailbox selection to Postgres via EF Core so the user's explicit
/// choice of mailbox survives an app restart. No credentials live here - only the alias/provider
/// the user picked - since that selection itself must remain an explicit, user-driven choice
/// rather than something Graph auth implicitly restores.
/// </summary>
public interface IMailboxSelectionStore
{
    Task<MailboxSelectionState> LoadAsync(CancellationToken ct);
    Task SaveAsync(MailboxSelectionState state, CancellationToken ct);
}

public sealed class MailboxSelectionState
{
    public string? SelectedAlias { get; set; }
    public string Provider { get; set; } = "personal";
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public static class MailboxOperationResponses
{
    public static string LiveMailboxUnavailable(string alias, string? operationId = null) =>
        JsonSerializer.Serialize(new
        {
            selectedMailbox = alias, operationId, status = "unavailable",
            message = "Live mailbox operations are not enabled. The dashboard uses sample data only."
        });
}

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

/// <summary>
/// Creates a <see cref="MailboxTools"/> instance bound to one of the current user's mailbox aliases. Registered as
/// scoped in DI (it holds no per-mailbox state itself); callers - Razor components, agents,
/// anything that needs to act on a specific mailbox - ask it for a <see cref="MailboxTools"/>
/// parameterized with that mailbox, rather than relying on an ambient "currently selected
/// mailbox" global.
/// </summary>
public sealed class MailboxToolsFactory
{
    private readonly IMailboxOperationStore _operationService;

    public MailboxToolsFactory(IMailboxOperationStore operationService)
    {
        _operationService = operationService;
    }

    public MailboxTools Create(string mailboxAlias) =>
        new(_operationService, mailboxAlias);
}
