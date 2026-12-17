using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TayOs.Data;

namespace TayOs.Components.Panes.Mail;

public sealed record PreparedMailboxOperation(
    Guid OwnerId,
    string OperationId,
    MailboxOperationType Type,
    string MailboxAlias,
    string Folder,
    IReadOnlyList<string> MessageIds,
    string? DestinationFolderId,
    string? TargetFolderId,
    DateTimeOffset ExpiresAtUtc,
    string Summary);

/// <summary>
/// Stores prepared mailbox operations bound to a mailbox + expiry, mirroring the JS extension's
/// prepare/confirm/cancel safety model: confirmations are rejected once a preview expires or
/// if they target a different mailbox. The hosted app only acknowledges reviews and dry runs;
/// it does not execute live writes. Postgres keeps the safety window across app restarts.
/// </summary>
public interface IMailboxOperationStore
{
    string PrepareReview(Guid ownerId, string mailboxAlias, string folder, int messageCount, string action = "review");
    string PrepareBatchMove(Guid ownerId, string mailboxAlias, string folder, IReadOnlyList<string> messageIds, string destinationFolderId);
    string PrepareBatchDelete(Guid ownerId, string mailboxAlias, string folder, IReadOnlyList<string> messageIds);
    string PrepareFolderDelete(Guid ownerId, string mailboxAlias, string folderId, string folderDisplayName);
    Task<string> ConfirmReviewAsync(Guid ownerId, string operationId, string? mailboxAlias, bool dryRun, CancellationToken cancellationToken = default);
    string CancelOperation(Guid ownerId, string operationId);
}

public sealed class MailboxOperationService : IMailboxOperationStore
{
    private static readonly TimeSpan OperationLifetime = TimeSpan.FromMinutes(5);

    private readonly OwnerScopedDbContextFactory _dbContextFactory;
    private readonly TimeProvider _time;

    public MailboxOperationService(OwnerScopedDbContextFactory dbContextFactory, TimeProvider time)
    {
        _dbContextFactory = dbContextFactory;
        _time = time;
    }

    public string PrepareReview(Guid ownerId, string mailboxAlias, string folder, int messageCount, string action = "review")
    {
        return StoreAndPreview(new PreparedMailboxOperation(
            ownerId,
            NewOperationId(),
            MailboxOperationType.Review,
            NormalizeAlias(mailboxAlias),
            folder,
            Array.Empty<string>(),
            DestinationFolderId: null,
            TargetFolderId: null,
            _time.GetUtcNow().Add(OperationLifetime),
            $"Prepared a {action} for {Math.Max(0, messageCount)} message(s) in {folder}."));
    }

    public string PrepareBatchMove(Guid ownerId, string mailboxAlias, string folder, IReadOnlyList<string> messageIds, string destinationFolderId)
    {
        if (messageIds.Count == 0)
        {
            return JsonSerializer.Serialize(new { message = "At least one messageId is required." });
        }

        if (string.IsNullOrWhiteSpace(destinationFolderId))
        {
            return JsonSerializer.Serialize(new { message = "destinationFolderId is required." });
        }

        return StoreAndPreview(new PreparedMailboxOperation(
            ownerId,
            NewOperationId(),
            MailboxOperationType.BatchMove,
            NormalizeAlias(mailboxAlias),
            folder,
            messageIds,
            destinationFolderId,
            TargetFolderId: null,
            _time.GetUtcNow().Add(OperationLifetime),
            $"Prepared a move of {messageIds.Count} message(s) from {folder} to folder {destinationFolderId}."));
    }

    public string PrepareBatchDelete(Guid ownerId, string mailboxAlias, string folder, IReadOnlyList<string> messageIds)
    {
        if (messageIds.Count == 0)
        {
            return JsonSerializer.Serialize(new { message = "At least one messageId is required." });
        }

        return StoreAndPreview(new PreparedMailboxOperation(
            ownerId,
            NewOperationId(),
            MailboxOperationType.BatchDelete,
            NormalizeAlias(mailboxAlias),
            folder,
            messageIds,
            DestinationFolderId: null,
            TargetFolderId: null,
            _time.GetUtcNow().Add(OperationLifetime),
            $"Prepared a delete of {messageIds.Count} message(s) from {folder}."));
    }

    public string PrepareFolderDelete(Guid ownerId, string mailboxAlias, string folderId, string folderDisplayName)
    {
        if (string.IsNullOrWhiteSpace(folderId))
        {
            return JsonSerializer.Serialize(new { message = "folderId is required." });
        }

        return StoreAndPreview(new PreparedMailboxOperation(
            ownerId,
            NewOperationId(),
            MailboxOperationType.FolderDelete,
            NormalizeAlias(mailboxAlias),
            folderDisplayName,
            Array.Empty<string>(),
            DestinationFolderId: null,
            TargetFolderId: folderId,
            _time.GetUtcNow().Add(OperationLifetime),
            $"Prepared deletion of folder '{folderDisplayName}' ({folderId})."));
    }

    public async Task<string> ConfirmReviewAsync(Guid ownerId, string operationId, string? mailboxAlias, bool dryRun, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return JsonSerializer.Serialize(new { message = "operationId is required." });
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync(ownerId, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, cancellationToken);
        // Retention takes row locks when deleting expired approvals. Hold this row until the decision commits.
        var record = await db.PreparedMailboxOperations.FromSql($"""
            SELECT operation.*, operation.xmin FROM prepared_mailbox_operations AS operation
            WHERE operation."OwnerId" = {ownerId} AND operation."OperationId" = {operationId}
            FOR UPDATE
            """).SingleOrDefaultAsync(cancellationToken);
        if (record is null || record.Status != PreparedOperationStatus.Prepared)
        {
            return JsonSerializer.Serialize(new { operationId, status = "not-found", message = "No prepared operation matches that ID; it may have expired or already executed." });
        }

        if (record.ExpiresAtUtc <= _time.GetUtcNow())
        {
            record.Status = PreparedOperationStatus.Expired;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return JsonSerializer.Serialize(new { operationId, status = "expired", message = "The prepared operation expired after 5 minutes. Prepare it again." });
        }

        if (record.ConnectionRevision != await CurrentRevision(db, record.MailboxAlias).SingleOrDefaultAsync(cancellationToken))
        {
            record.Status = PreparedOperationStatus.Expired;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return JsonSerializer.Serialize(new { operationId, status = "stale-connection", message = "The account was reconnected after this operation was prepared. Prepare it again." });
        }

        var confirmingAlias = string.IsNullOrWhiteSpace(mailboxAlias) ? record.MailboxAlias : NormalizeAlias(mailboxAlias);
        if (!string.Equals(confirmingAlias, record.MailboxAlias, StringComparison.OrdinalIgnoreCase))
        {
            return JsonSerializer.Serialize(new
            {
                operationId,
                status = "mailbox-mismatch",
                message = $"This operation is bound to mailbox '{record.MailboxAlias}' and cannot be executed against '{confirmingAlias}'."
            });
        }

        if (dryRun)
        {
            return JsonSerializer.Serialize(new
            {
                operationId,
                mailboxAlias = record.MailboxAlias,
                status = "confirmed-dry-run",
                dryRun = true,
                summary = record.Summary,
                message = "Dry run confirmed: the operation is prepared and safe to execute only after explicit non-dry-run approval."
            });
        }

        if (record.Type != MailboxOperationType.Review)
        {
            return MailboxTools.LiveMailboxUnavailable(record.MailboxAlias, operationId);
        }

        // Acknowledging a review consumes it without writing anything to the provider.
        record.Status = PreparedOperationStatus.Executed;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return JsonSerializer.Serialize(new { operationId, status = "confirmed", message = "Review acknowledged; no provider data was changed." });
    }

    public string CancelOperation(Guid ownerId, string operationId)
    {
        using var db = _dbContextFactory.CreateDbContext(ownerId);
        var cancelled = db.PreparedMailboxOperations
            .Where(o => o.OperationId == operationId && o.Status == PreparedOperationStatus.Prepared)
            .ExecuteUpdate(update => update.SetProperty(o => o.Status, PreparedOperationStatus.Canceled));
        return JsonSerializer.Serialize(new { operationId, status = cancelled == 1 ? "canceled" : "not-found" });
    }

    private string StoreAndPreview(PreparedMailboxOperation operation)
    {
        using var db = _dbContextFactory.CreateDbContext(operation.OwnerId);
        using var transaction = db.Database.BeginTransaction();
        OwnerScopedDbContextFactory.LockOwner(db, operation.OwnerId);
        db.PreparedMailboxOperations.Add(new PreparedMailboxOperationRecord
        {
            OwnerId = operation.OwnerId,
            OperationId = operation.OperationId,
            Type = operation.Type,
            MailboxAlias = operation.MailboxAlias,
            Folder = operation.Folder,
            MessageIds = operation.MessageIds.ToList(),
            DestinationFolderId = operation.DestinationFolderId,
            TargetFolderId = operation.TargetFolderId,
            ExpiresAtUtc = operation.ExpiresAtUtc,
            Summary = operation.Summary,
            Status = PreparedOperationStatus.Prepared,
            CreatedAtUtc = _time.GetUtcNow(),
            ConnectionRevision = CurrentRevision(db, operation.MailboxAlias).SingleOrDefault()
        });
        try
        {
            db.SaveChanges();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.ForeignKeyViolation,
            ConstraintName: TayOsDbContext.PreparedOperationAccountForeignKey
        })
        {
            return JsonSerializer.Serialize(new
            {
                mailboxAlias = operation.MailboxAlias,
                status = "mailbox-not-found",
                message = "Select an existing mailbox before preparing an operation."
            });
        }

        transaction.Commit();
        return Preview(operation);
    }

    private static IQueryable<Guid?> CurrentRevision(TayOsDbContext db, string alias) =>
        db.ConnectedAccounts.Where(account => account.ConnectionId == alias).Select(account => (Guid?)account.Revision);

    private static string Preview(PreparedMailboxOperation operation)
    {
        return JsonSerializer.Serialize(new
        {
            operationId = operation.OperationId,
            type = operation.Type.ToString(),
            mailboxAlias = operation.MailboxAlias,
            folder = operation.Folder,
            messageCount = operation.MessageIds.Count,
            expiresAtUtc = operation.ExpiresAtUtc,
            summary = operation.Summary,
            status = "prepared"
        });
    }

    private static string NewOperationId() => $"mail-{Guid.NewGuid():N}";

    private static string NormalizeAlias(string? alias) => string.IsNullOrWhiteSpace(alias) ? "workiq" : alias;
}
