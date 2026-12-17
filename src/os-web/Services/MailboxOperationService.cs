using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TayOs.Data;

namespace TayOs.Services;

public enum MailboxOperationType
{
    Review,
    BatchMove,
    BatchDelete,
    FolderDelete
}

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
/// prepare/confirm/cancel safety model: nothing destructive ever runs until a caller explicitly
/// confirms the exact operation ID with dryRun = false, and confirmations are rejected once the
/// operation expires or if they target a different mailbox than the one it was prepared for.
/// Prepared operations are persisted to Postgres (rather than kept only in an in-process
/// dictionary) so the safety window and its audit trail survive an app restart.
/// </summary>
public sealed class MailboxOperationService
{
    private static readonly TimeSpan OperationLifetime = TimeSpan.FromMinutes(5);

    private readonly MailboxAuthService _authService;
    private readonly OwnerScopedDbContextFactory _dbContextFactory;

    public MailboxOperationService(MailboxAuthService authService, OwnerScopedDbContextFactory dbContextFactory)
    {
        _authService = authService;
        _dbContextFactory = dbContextFactory;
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
            DateTimeOffset.UtcNow.Add(OperationLifetime),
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
            DateTimeOffset.UtcNow.Add(OperationLifetime),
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
            DateTimeOffset.UtcNow.Add(OperationLifetime),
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
            DateTimeOffset.UtcNow.Add(OperationLifetime),
            $"Prepared deletion of folder '{folderDisplayName}' ({folderId})."));
    }

    public async Task<string> ConfirmReviewAsync(Guid ownerId, string operationId, string? mailboxAlias, bool dryRun, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return JsonSerializer.Serialize(new { message = "operationId is required." });
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync(ownerId, cancellationToken);
        var record = await db.PreparedMailboxOperations.SingleOrDefaultAsync(
            operation => operation.OperationId == operationId
                && db.MailboxAccounts.Any(account => account.OwnerId == operation.OwnerId
                    && account.Alias == operation.MailboxAlias),
            cancellationToken);
        if (record is null || record.Status != PreparedOperationStatus.Prepared)
        {
            return JsonSerializer.Serialize(new { operationId, status = "not-found", message = "No prepared operation matches that ID; it may have expired or already executed." });
        }

        if (record.ExpiresAtUtc < DateTimeOffset.UtcNow)
        {
            record.Status = PreparedOperationStatus.Expired;
            await db.SaveChangesAsync(cancellationToken);
            return JsonSerializer.Serialize(new { operationId, status = "expired", message = "The prepared operation expired after 5 minutes. Prepare it again." });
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

        // Executing consumes the prepared operation: it is single-use, matching the JS
        // extension's behavior where an executed (or canceled) operation cannot be replayed.
        record.Status = PreparedOperationStatus.Executed;
        await db.SaveChangesAsync(cancellationToken);

        var operation = new PreparedMailboxOperation(
            record.OwnerId,
            record.OperationId,
            record.Type,
            record.MailboxAlias,
            record.Folder,
            record.MessageIds,
            record.DestinationFolderId,
            record.TargetFolderId,
            record.ExpiresAtUtc,
            record.Summary);

        return operation.Type switch
        {
            MailboxOperationType.Review => JsonSerializer.Serialize(new { operationId, status = "confirmed", message = "Review acknowledged; no Graph write was required for a review-only operation." }),
            MailboxOperationType.BatchMove => await ExecuteBatchMoveAsync(operation, cancellationToken),
            MailboxOperationType.BatchDelete => await ExecuteBatchDeleteAsync(operation, cancellationToken),
            MailboxOperationType.FolderDelete => await ExecuteFolderDeleteAsync(operation, cancellationToken),
            _ => JsonSerializer.Serialize(new { operationId, status = "unsupported" })
        };
    }

    public string CancelOperation(Guid ownerId, string operationId)
    {
        using var db = _dbContextFactory.CreateDbContext(ownerId);
        var record = db.PreparedMailboxOperations.SingleOrDefault(operation => operation.OperationId == operationId);
        if (record is null || record.Status != PreparedOperationStatus.Prepared)
        {
            return JsonSerializer.Serialize(new { operationId, status = "not-found" });
        }

        record.Status = PreparedOperationStatus.Canceled;
        db.SaveChanges();
        return JsonSerializer.Serialize(new { operationId, status = "canceled" });
    }

    private async Task<string> ExecuteBatchMoveAsync(PreparedMailboxOperation operation, CancellationToken cancellationToken)
    {
        var graphClient = _authService.CreateGraphClient(operation.OwnerId, operation.MailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        var results = new List<object>();
        foreach (var messageId in operation.MessageIds)
        {
            try
            {
                var moved = await graphClient.Me.Messages[messageId].Move.PostAsync(
                    new Microsoft.Graph.Me.Messages.Item.Move.MovePostRequestBody { DestinationId = operation.DestinationFolderId },
                    cancellationToken: cancellationToken);
                results.Add(new { messageId, status = "moved", newId = moved?.Id });
            }
            catch (Exception ex)
            {
                // Graph did not return a definitive success; report the item as failed rather
                // than assuming success or silently retrying an ambiguous write.
                results.Add(new { messageId, status = "failed", error = ex.Message });
            }
        }

        return JsonSerializer.Serialize(new
        {
            operationId = operation.OperationId,
            mailboxAlias = operation.MailboxAlias,
            status = "executed",
            action = "move",
            results
        });
    }

    private async Task<string> ExecuteBatchDeleteAsync(PreparedMailboxOperation operation, CancellationToken cancellationToken)
    {
        var graphClient = _authService.CreateGraphClient(operation.OwnerId, operation.MailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        var results = new List<object>();
        foreach (var messageId in operation.MessageIds)
        {
            try
            {
                await graphClient.Me.Messages[messageId].DeleteAsync(cancellationToken: cancellationToken);
                results.Add(new { messageId, status = "deleted" });
            }
            catch (Exception ex)
            {
                results.Add(new { messageId, status = "failed", error = ex.Message });
            }
        }

        return JsonSerializer.Serialize(new
        {
            operationId = operation.OperationId,
            mailboxAlias = operation.MailboxAlias,
            status = "executed",
            action = "delete",
            results
        });
    }

    private async Task<string> ExecuteFolderDeleteAsync(PreparedMailboxOperation operation, CancellationToken cancellationToken)
    {
        var graphClient = _authService.CreateGraphClient(operation.OwnerId, operation.MailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        try
        {
            await graphClient.Me.MailFolders[operation.TargetFolderId].DeleteAsync(cancellationToken: cancellationToken);
            return JsonSerializer.Serialize(new
            {
                operationId = operation.OperationId,
                mailboxAlias = operation.MailboxAlias,
                status = "executed",
                action = "delete-folder",
                folderId = operation.TargetFolderId
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                operationId = operation.OperationId,
                mailboxAlias = operation.MailboxAlias,
                status = "failed",
                action = "delete-folder",
                folderId = operation.TargetFolderId,
                error = ex.Message
            });
        }
    }

    private string StoreAndPreview(PreparedMailboxOperation operation)
    {
        using var db = _dbContextFactory.CreateDbContext(operation.OwnerId);
        using var transaction = db.Database.BeginTransaction();
        db.PreparedMailboxOperations
            .Where(record => record.ExpiresAtUtc < DateTimeOffset.UtcNow)
            .ExecuteDelete();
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
            CreatedAtUtc = DateTimeOffset.UtcNow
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
