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
